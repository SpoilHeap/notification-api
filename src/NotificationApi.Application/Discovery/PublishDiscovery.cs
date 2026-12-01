using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotificationApi.Application.ApiAccess;
using NotificationApi.Domain.ApiClients;

namespace NotificationApi.Application.Discovery;

/// <summary>
/// Makes sure the API token exists, then announces the add-on to HA through Supervisor discovery (spec §9.4).
/// Runs on every start with the same token: the Supervisor de-duplicates identical messages, and the
/// integration's stored token stays valid. Transient failures are retried with exponential backoff.
/// A token rotation re-publishes with <see cref="RepublishAsync"/>, which supersedes a start-up publication still
/// retrying with the old token (see <see cref="DiscoveryStatusStore"/>).
/// </summary>
public sealed partial class PublishDiscovery(
    EnsureApiToken ensureApiToken,
    IDiscoveryPublisher publisher,
    DiscoveryStatusStore status,
    IOptions<DiscoveryOptions> options,
    TimeProvider time,
    ILogger<PublishDiscovery> logger)
{
    /// <summary>The discovery service name, listed under <c>discovery:</c> in config.yaml and the integration's manifest.</summary>
    public const string ServiceName = "notification_api";

    private const string NotAnAddOn = "SUPERVISOR_TOKEN is not set: not running as an HA add-on.";

    /// <summary>The start-up publication, with retries.</summary>
    public async Task<DiscoveryStatus> HandleAsync(CancellationToken cancellationToken)
    {
        var publication = status.BeginPublication();

        // The token is provisioned even when discovery is skipped, so the manual fallback can show it.
        var token = await ensureApiToken.HandleAsync(cancellationToken);
        if (token.IsFailure)
        {
            LogNoToken(logger, token.Error.Code);
            return await RecordAsync(publication, DiscoveryStatus.Failed(token.Error.Message, 0, time.GetUtcNow()), cancellationToken);
        }

        if (!publisher.IsConfigured)
        {
            LogSkipped(logger);
            return await RecordAsync(publication, DiscoveryStatus.Skipped(NotAnAddOn, time.GetUtcNow()), cancellationToken);
        }

        var settings = options.Value;
        var message = MessageFor(token.Value);
        var delay = settings.InitialRetryDelay;

        for (var attempt = 1; ; attempt++)
        {
            var outcome = await AttemptAsync(publication, message, attempt, attempt < settings.MaxAttempts ? delay : null, cancellationToken);
            if (outcome is null)
            {
                return status.Current; // superseded by a token rotation
            }

            if (outcome.State != DiscoveryState.Pending)
            {
                return outcome;
            }

            await Task.Delay(delay, time, cancellationToken);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, settings.MaxRetryDelay.Ticks));
        }
    }

    /// <summary>
    /// Publishes <paramref name="token"/> once, with no retry: the token rotation, which waits for the answer
    /// (spec §8.3 "Rotation"). The message keeps the service name, so the Supervisor replaces the config of its
    /// existing message (same uuid) and pushes it to HA, which hands it to the integration's <c>async_step_hassio</c>.
    /// </summary>
    public async Task<DiscoveryStatus> RepublishAsync(ApiToken token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        var publication = status.BeginPublication();
        if (!publisher.IsConfigured)
        {
            LogSkipped(logger);
            return await RecordAsync(publication, DiscoveryStatus.Skipped(NotAnAddOn, time.GetUtcNow()), cancellationToken);
        }

        return await AttemptAsync(publication, MessageFor(token), 1, retryDelay: null, cancellationToken) ?? status.Current;
    }

    private DiscoveryMessage MessageFor(ApiToken token)
    {
        var settings = options.Value;
        return new DiscoveryMessage(ServiceName, new DiscoveryConfig(settings.Host, settings.Port, token));
    }

    /// <summary>
    /// One attempt, unless a newer publication has begun (then null). Returns the status it recorded: Pending when
    /// it failed and will be retried after <paramref name="retryDelay"/> (null: no retry).
    /// </summary>
    private async Task<DiscoveryStatus?> AttemptAsync(long publication, DiscoveryMessage message, int attempt, TimeSpan? retryDelay, CancellationToken cancellationToken)
    {
        await status.Attempts.WaitAsync(cancellationToken);
        try
        {
            if (!status.IsLatest(publication))
            {
                LogSuperseded(logger);
                return null;
            }

            var result = await publisher.PublishAsync(message, cancellationToken);
            if (result.IsSuccess)
            {
                LogPublished(logger, result.Value.Uuid, message.Config.Host, message.Config.Port, attempt);
                return Set(DiscoveryStatus.Published(result.Value.Uuid, attempt, time.GetUtcNow()));
            }

            var error = result.Error;
            if (retryDelay is { } delay && DiscoveryErrors.IsTransient(error))
            {
                LogRetrying(logger, attempt, options.Value.MaxAttempts, error.Code, error.Message, delay);
                return Set(DiscoveryStatus.Retrying(error.Message, attempt, time.GetUtcNow()));
            }

            LogFailed(logger, attempt, error.Code, error.Message);
            return Set(DiscoveryStatus.Failed(error.Message, attempt, time.GetUtcNow()));
        }
        finally
        {
            status.Attempts.Release();
        }
    }

    /// <summary>Records <paramref name="value"/> unless a newer publication has begun, and returns the current status.</summary>
    private async Task<DiscoveryStatus> RecordAsync(long publication, DiscoveryStatus value, CancellationToken cancellationToken)
    {
        await status.Attempts.WaitAsync(cancellationToken);
        try
        {
            return status.IsLatest(publication) ? Set(value) : status.Current;
        }
        finally
        {
            status.Attempts.Release();
        }
    }

    private DiscoveryStatus Set(DiscoveryStatus value)
    {
        status.Set(value);
        return value;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Supervisor discovery stopped: a token rotation published a newer message.")]
    private static partial void LogSuperseded(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Supervisor discovery skipped: SUPERVISOR_TOKEN is not set (not running as an HA add-on).")]
    private static partial void LogSkipped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Published Supervisor discovery {Uuid} for {Host}:{Port} (attempt {Attempt}).")]
    private static partial void LogPublished(ILogger logger, string uuid, string host, int port, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Supervisor discovery attempt {Attempt}/{MaxAttempts} failed ({Code}: {Detail}). Retrying in {Delay}.")]
    private static partial void LogRetrying(ILogger logger, int attempt, int maxAttempts, string code, string detail, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Supervisor discovery failed after {Attempts} attempt(s) ({Code}: {Detail}). Set up or re-authenticate the integration with the token from the Integration page.")]
    private static partial void LogFailed(ILogger logger, int attempts, string code, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Supervisor discovery not attempted: no usable API token ({Code}).")]
    private static partial void LogNoToken(ILogger logger, string code);
}
