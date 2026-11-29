namespace NotificationApi.Application.Common;

/// <summary>
/// Encrypts a value that only has to survive a round trip through a page (e.g. a form waiting for a confirmation), for
/// a limited time. Each <c>purpose</c> is isolated: a value protected for one purpose, or by
/// <see cref="ISecretProtector"/>, can't be read for another. Implemented with ASP.NET Data Protection.
/// </summary>
public interface ITimeLimitedProtector
{
    string Protect(string purpose, string plaintext, TimeSpan lifetime);

    /// <summary>Fails with <see cref="SecretErrors.Unreadable"/> if the value expired, belongs to another purpose or can't be decrypted.</summary>
    Result<string> Unprotect(string purpose, string protectedValue);
}
