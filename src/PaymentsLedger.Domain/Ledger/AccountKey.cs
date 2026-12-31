namespace PaymentsLedger.Domain.Ledger;

/// <summary>Identifies an account. Only <see cref="AccountCode.MerchantPayable"/> belongs to a merchant.</summary>
public sealed record AccountKey
{
    private AccountKey(AccountCode code, Currency currency, Guid? merchantId)
    {
        Code = code;
        Currency = currency;
        MerchantId = merchantId;
    }

    public AccountCode Code { get; }

    public Currency Currency { get; }

    public Guid? MerchantId { get; }

    public static AccountKey ForMerchant(Guid merchantId, Currency currency) =>
        new(AccountCode.MerchantPayable, currency, merchantId);

    public static AccountKey Platform(AccountCode code, Currency currency) =>
        code == AccountCode.MerchantPayable
            ? throw new ArgumentException("This account requires a merchant.", nameof(code))
            : new(code, currency, merchantId: null);
}
