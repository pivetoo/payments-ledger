using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PaymentsLedger.Infrastructure.Webhooks;

/// <summary>
/// Signatures in the form <c>t=unix-seconds,v1=hex</c>, an HMAC-SHA256 of <c>timestamp.body</c>. The gateway signs
/// its notifications this way, and so do we when notifying merchants.
/// </summary>
public static class WebhookSignature
{
    /// <summary>Limits how long a captured notification can be sent again.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static string Create(ReadOnlySpan<byte> body, string secret, DateTimeOffset now)
    {
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        return $"t={timestamp},v1={ComputeHash(timestamp, body, secret)}";
    }

    public static bool IsValid(string? header, ReadOnlySpan<byte> body, string? secret, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(secret)
            || header?.Split(',') is not [var timestampPart, var hashPart]
            || !timestampPart.StartsWith("t=", StringComparison.Ordinal)
            || !hashPart.StartsWith("v1=", StringComparison.Ordinal)
            || !long.TryParse(timestampPart[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
        {
            return false;
        }

        // Compared as numbers, because a timestamp far out of range cannot be converted to a date.
        var current = now.ToUnixTimeSeconds();
        var tolerance = (long)Tolerance.TotalSeconds;
        if (timestamp < current - tolerance || timestamp > current + tolerance)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(ComputeHash(timestampPart[2..], body, secret)), Encoding.UTF8.GetBytes(hashPart[3..]));
    }

    private static string ComputeHash(string timestamp, ReadOnlySpan<byte> body, string secret)
    {
        byte[] signed = [.. Encoding.UTF8.GetBytes($"{timestamp}."), .. body];

        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed));
    }
}
