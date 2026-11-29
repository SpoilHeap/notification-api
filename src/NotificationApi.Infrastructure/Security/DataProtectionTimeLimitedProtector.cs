using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using NotificationApi.Application.Common;

namespace NotificationApi.Infrastructure.Security;

/// <summary>
/// <see cref="ITimeLimitedProtector"/> over ASP.NET Data Protection's time-limited protector, under its own purpose
/// root (never <see cref="DataProtectionSecretProtector.Purpose"/>), then the caller's purpose.
/// </summary>
internal sealed class DataProtectionTimeLimitedProtector(IDataProtectionProvider provider) : ITimeLimitedProtector
{
    public const string Purpose = "NotificationApi.TimeLimited.v1";

    public string Protect(string purpose, string plaintext, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return For(purpose).Protect(plaintext, lifetime);
    }

    public Result<string> Unprotect(string purpose, string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        try
        {
            return For(purpose).Unprotect(protectedValue, out _);
        }
        catch (CryptographicException)
        {
            return SecretErrors.Unreadable; // expired, another purpose, or not ours
        }
    }

    private ITimeLimitedDataProtector For(string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return provider.CreateProtector(Purpose, purpose).ToTimeLimitedDataProtector();
    }
}
