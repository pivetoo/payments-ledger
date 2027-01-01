namespace PaymentsLedger.Domain.Webhooks;

/// <summary>An address where a merchant wants to be told about final results.</summary>
public sealed class WebhookEndpoint(
    Guid id, Guid merchantId, string url, byte[] secretEncrypted, DateTimeOffset createdAt)
{
    public const int MaxUrlLength = 2048;

    public Guid Id { get; private set; } = id;

    public Guid MerchantId { get; private set; } = merchantId;

    public string Url { get; private set; } = url;

    public byte[] SecretEncrypted { get; private set; } = secretEncrypted;

    public bool Active { get; private set; } = true;

    public DateTimeOffset CreatedAt { get; private set; } = createdAt;

    /// <summary>
    /// Only looks at the text. What the host name points to can change at any time, so the address is checked
    /// whenever a connection is opened.
    /// </summary>
    public static bool IsValidUrl(string? url, bool allowHttp) =>
        url is { Length: <= MaxUrlLength }
        && !url.Any(character => char.IsControl(character) || char.IsWhiteSpace(character))
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (allowHttp && uri.Scheme == Uri.UriSchemeHttp))
        && uri.Host.Length > 0
        && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0;
}
