namespace PaymentsLedger.Domain.Ledger;

public enum AccountCode
{
    GatewayReceivable = 1,
    Cash,
    MerchantPayable,
    PlatformFeeRevenue,
    GatewayFeeExpense
}

public enum AccountType
{
    Asset = 1,
    Liability,
    Revenue,
    Expense
}

public static class AccountCodeExtensions
{
    public static AccountType GetAccountType(this AccountCode code) => code switch
    {
        AccountCode.GatewayReceivable or AccountCode.Cash => AccountType.Asset,
        AccountCode.MerchantPayable => AccountType.Liability,
        AccountCode.PlatformFeeRevenue => AccountType.Revenue,
        AccountCode.GatewayFeeExpense => AccountType.Expense,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null)
    };

    /// <summary>The side that increases the balance of this type of account.</summary>
    public static EntryDirection GetNormalSide(this AccountType type) =>
        type is AccountType.Asset or AccountType.Expense ? EntryDirection.Debit : EntryDirection.Credit;
}
