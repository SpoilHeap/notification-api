using System.Globalization;
using NotificationApi.Application.Common;

namespace NotificationApi.Application.Tests.Fakes;

/// <summary>Reversible "encryption" that names its purpose and expiry, read against <paramref name="time"/>.</summary>
internal sealed class FakeTimeLimitedProtector(TimeProvider time) : ITimeLimitedProtector
{
    private const string Prefix = "limited:";

    public string Protect(string purpose, string plaintext, TimeSpan lifetime) =>
        $"{Prefix}{purpose}|{(time.GetUtcNow() + lifetime).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}|{new string(plaintext.Reverse().ToArray())}";

    public Result<string> Unprotect(string purpose, string protectedValue)
    {
        var parts = protectedValue.StartsWith(Prefix, StringComparison.Ordinal) ? protectedValue[Prefix.Length..].Split('|', 3) : [];
        if (parts.Length != 3
            || parts[0] != purpose
            || !long.TryParse(parts[1], CultureInfo.InvariantCulture, out var expires)
            || time.GetUtcNow().ToUnixTimeMilliseconds() >= expires)
        {
            return SecretErrors.Unreadable;
        }

        return new string(parts[2].Reverse().ToArray());
    }
}
