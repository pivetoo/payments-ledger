using System.Security.Claims;
using OpenIddict.Abstractions;

namespace PaymentsLedger.Api.Auth;

/// <summary>OAuth scopes. Merchants have the payment scopes and admins have the ledger scope. Each one is also the name of the authorization policy that requires it.</summary>
public static class Scopes
{
    public const string PaymentsRead = "payments:read";
    public const string PaymentsWrite = "payments:write";
    public const string LedgerAdmin = "ledger:admin";
}

public static class MerchantClaims
{
    public const string MerchantId = "merchant_id";

    public static Guid GetMerchantId(this ClaimsPrincipal user) =>
        Guid.Parse(user.GetClaim(MerchantId)
            ?? throw new InvalidOperationException("The token does not belong to a merchant."));
}
