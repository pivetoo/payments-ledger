using System.Security.Cryptography;
using System.Text;
using PaymentsLedger.Infrastructure.Webhooks;

namespace PaymentsLedger.IntegrationTests.Webhooks;

public class SecretProtectorTests
{
    private readonly SecretProtector _protector = new(ApiFactory.WebhookEncryptionKey);
    private readonly Guid _endpointId = Guid.NewGuid();

    [Fact]
    public void Restores_what_it_encrypted()
    {
        var encrypted = _protector.Encrypt("whsec_test", _endpointId);

        Assert.Equal("whsec_test", _protector.Decrypt(encrypted, _endpointId));
        Assert.DoesNotContain("whsec_test", Encoding.Latin1.GetString(encrypted));
    }

    [Fact]
    public void Encrypting_twice_gives_different_results() =>
        Assert.NotEqual(_protector.Encrypt("same", _endpointId), _protector.Encrypt("same", _endpointId));

    [Fact]
    public void A_secret_copied_to_another_endpoint_cannot_be_read() =>
        Assert.ThrowsAny<CryptographicException>(
            () => _protector.Decrypt(_protector.Encrypt("whsec_test", _endpointId), Guid.NewGuid()));

    [Fact]
    public void Another_key_cannot_read_it()
    {
        var other = new SecretProtector(Convert.ToBase64String(new byte[32]));

        Assert.ThrowsAny<CryptographicException>(
            () => other.Decrypt(_protector.Encrypt("whsec_test", _endpointId), _endpointId));
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("c2hvcnQ=")]
    public void Rejects_a_key_of_the_wrong_size(string key)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => new SecretProtector(key));

        Assert.Contains("Webhooks:EncryptionKey", exception.Message);
        Assert.DoesNotContain(key, exception.Message);
    }
}
