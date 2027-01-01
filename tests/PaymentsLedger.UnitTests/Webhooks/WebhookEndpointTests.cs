using PaymentsLedger.Domain.Webhooks;

namespace PaymentsLedger.UnitTests.Webhooks;

public class WebhookEndpointTests
{
    [Theory]
    [InlineData("https://merchant.example.com/hooks?source=payments")]
    [InlineData("https://merchant.example.com:8443/hooks")]
    public void Accepts_https(string url) => Assert.True(WebhookEndpoint.IsValidUrl(url, allowHttp: false));

    [Fact]
    public void Accepts_http_only_when_allowed()
    {
        Assert.True(WebhookEndpoint.IsValidUrl("http://localhost:5000/hooks", allowHttp: true));
        Assert.False(WebhookEndpoint.IsValidUrl("http://localhost:5000/hooks", allowHttp: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/hooks")]
    [InlineData("merchant.example.com")]
    [InlineData("ftp://merchant.example.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://")]
    [InlineData("https://user:password@merchant.example.com")]
    [InlineData("https://merchant.example.com/#part")]
    [InlineData(" https://merchant.example.com")]
    [InlineData("https://merchant.example.com/a\nb")]
    public void Rejects_anything_else(string? url) => Assert.False(WebhookEndpoint.IsValidUrl(url, allowHttp: true));

    [Fact]
    public void Limits_the_length()
    {
        const string start = "https://merchant.example.com/";

        Assert.True(WebhookEndpoint.IsValidUrl(start + new string('a', 2048 - start.Length), allowHttp: false));
        Assert.False(WebhookEndpoint.IsValidUrl(start + new string('a', 2049 - start.Length), allowHttp: false));
    }
}
