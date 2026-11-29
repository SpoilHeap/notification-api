using Microsoft.AspNetCore.Http.HttpResults;
using NotificationApi.Application.Telegram;
using NotificationApi.Domain.Telegram;
using NotificationApi.Web.Authentication;

namespace NotificationApi.Web.Ui;

/// <summary>
/// Small JSON endpoints for the web UI's plain-JS bits (spec §10). Ingress only (the UI's scheme, never the API
/// token), and not part of the OpenAPI contract.
/// </summary>
internal static class UiEndpoints
{
    public static IEndpointRouteBuilder MapUi(this IEndpointRouteBuilder app)
    {
        // The contact page polls this every 2 s while a Telegram link is shown (spec §6 "Linking").
        app.MapGet("/contacts/{name}/telegram-link/{id}", GetTelegramLinkStatusAsync)
            .RequireAuthorization(AuthPolicies.Ingress)
            .ExcludeFromDescription();
        return app;
    }

    private static async Task<Results<Ok<TelegramLinkStatusResponse>, NotFound>> GetTelegramLinkStatusAsync(
        string name,
        string id,
        GetTelegramLinkStatus getStatus,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParseExact(id, "N", out var linkId))
        {
            return TypedResults.NotFound();
        }

        var status = await getStatus.HandleAsync(name, new TelegramLinkId(linkId), cancellationToken);
        return status.IsSuccess
            ? TypedResults.Ok(new TelegramLinkStatusResponse(status.Value.State.ToString().ToLowerInvariant(), status.Value.LinkedAt))
            : TypedResults.NotFound();
    }

    /// <param name="State"><c>pending</c>, <c>linked</c> or <c>expired</c>.</param>
    /// <param name="LinkedAt">When the link was used.</param>
    internal sealed record TelegramLinkStatusResponse(string State, DateTimeOffset? LinkedAt);
}
