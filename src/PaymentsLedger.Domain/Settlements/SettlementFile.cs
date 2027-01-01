using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Payments;

namespace PaymentsLedger.Domain.Settlements;

public enum SettlementLineType
{
    Charge = 1,
    Refund
}

/// <summary>What the gateway says it did with one charge or refund. Amounts are in minor units.</summary>
public sealed record SettlementEntry(
    int LineNumber, string GatewayReference, SettlementLineType Type, long GrossAmount, long FeeAmount,
    Currency Currency, DateTimeOffset SettledAt)
{
    /// <summary>What the line adds to the money received. A refund takes money away, and its fee takes more.</summary>
    public long NetAmount => Type == SettlementLineType.Charge ? GrossAmount - FeeAmount : -(GrossAmount + FeeAmount);
}

public sealed record SettlementFileError(int LineNumber, string Message);

/// <summary>
/// A settlement file in CSV. Reading is strict: money is posted from these lines, so one that cannot be fully
/// understood rejects the whole file.
/// </summary>
public sealed class SettlementFile
{
    public const int MaxErrors = 20;

    private const string Header = "gateway_reference,type,gross_amount,fee_amount,net_amount,currency,settled_at";
    private const int MaxReferenceLength = 255;
    private const string AmountMessage = "must be an integer in minor units, from 0 to 99999999999";

    // The ledger keeps these dates forever, so a wrong one could not be corrected.
    private static readonly DateTimeOffset Earliest = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan ClockDifference = TimeSpan.FromDays(1);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private SettlementFile(IReadOnlyList<SettlementEntry> entries, IReadOnlyList<SettlementFileError> errors)
    {
        Entries = entries;
        Errors = errors;
    }

    /// <summary>Empty if there are errors.</summary>
    public IReadOnlyList<SettlementEntry> Entries { get; }

    public IReadOnlyList<SettlementFileError> Errors { get; }

    public static SettlementFile Parse(ReadOnlySpan<byte> content, DateTimeOffset now)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(content).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        }
        catch (DecoderFallbackException)
        {
            return Rejected(1, "The file must be encoded in UTF-8.");
        }

        var lines = (text.EndsWith('\n') ? text[..^1] : text).Split('\n');

        if (lines[0] != Header)
        {
            return Rejected(1, $"The first line must be: {Header}");
        }

        if (lines.Length == 1)
        {
            return Rejected(1, "The file has no lines after the header.");
        }

        var entries = new List<SettlementEntry>(lines.Length - 1);
        var errors = new List<SettlementFileError>();

        for (var i = 1; i < lines.Length && errors.Count < MaxErrors; i++)
        {
            if (TryParseLine(i + 1, lines[i], now, out var entry, out var message))
            {
                entries.Add(entry);
            }
            else
            {
                errors.Add(new SettlementFileError(i + 1, message));
            }
        }

        return new SettlementFile(errors.Count == 0 ? entries : [], errors);
    }

    private static SettlementFile Rejected(int lineNumber, string message) =>
        new([], [new SettlementFileError(lineNumber, message)]);

    private static bool TryParseLine(
        int number, string line, DateTimeOffset now, [NotNullWhen(true)] out SettlementEntry? entry, [NotNullWhen(false)] out string? message)
    {
        entry = null;

        if (line.Split(',') is not [var reference, var typeText, var grossText, var feeText, var netText,
            var currencyText, var settledAtText])
        {
            message = "There must be 7 values.";
            return false;
        }

        message = null;
        SettlementLineType? type = typeText switch
        {
            "charge" => SettlementLineType.Charge,
            "refund" => SettlementLineType.Refund,
            _ => null
        };
        Currency? currency = Enum.GetValues<Currency>().Cast<Currency?>()
            .SingleOrDefault(value => value.ToString() == currencyText);

        if (reference.Length is 0 or > MaxReferenceLength
            || reference.Any(character => character is '"' || char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            message = "gateway_reference is missing or has characters that are not allowed.";
        }
        else if (type is null)
        {
            message = "type must be charge or refund.";
        }
        else if (!TryParseAmount(grossText, out var gross))
        {
            message = $"gross_amount {AmountMessage}.";
        }
        else if (!TryParseAmount(feeText, out var fee))
        {
            message = $"fee_amount {AmountMessage}.";
        }
        else if (currency is null)
        {
            message = "currency must be BRL or USD.";
        }
        else if (!DateTimeOffset.TryParseExact(
            settledAtText, "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
            out var settledAt) || !HasOffset(settledAtText))
        {
            message = "settled_at must be a date and time with an offset, such as 2027-01-15T12:00:00Z.";
        }
        else if (settledAt < Earliest || settledAt > now + ClockDifference)
        {
            message = "settled_at is too far in the past or in the future.";
        }
        else
        {
            entry = new SettlementEntry(
                number, reference, type.Value, gross, fee, currency.Value, settledAt.ToUniversalTime());

            if (netText != entry.NetAmount.ToString(CultureInfo.InvariantCulture))
            {
                message = $"net_amount must be {entry.NetAmount}.";
            }
        }

        return message is null;
    }

    // Converting back also rejects other ways to write the same number, such as leading zeros.
    private static bool TryParseAmount(string text, out long amount) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out amount)
        && amount <= Payment.MaxAmount
        && text == amount.ToString(CultureInfo.InvariantCulture);

    private static bool HasOffset(string text) => text.Length > "yyyy-MM-ddTHH:mm:ss".Length;
}
