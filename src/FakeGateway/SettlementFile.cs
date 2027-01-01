using System.Globalization;

namespace FakeGateway;

/// <summary>Writes the settlement file that a gateway would send at the end of a day.</summary>
internal static class SettlementFile
{
    private const int ChargeFeeBasisPoints = 250;

    private sealed record Line(string Reference, string Type, long Gross, long Fee, string Currency, DateTimeOffset At)
    {
        public long Net => Type == "charge" ? Gross - Fee : -(Gross + Fee);

        public override string ToString() => string.Create(
            CultureInfo.InvariantCulture,
            $"{Reference},{Type},{Gross},{Fee},{Net},{Currency},{At:yyyy-MM-dd'T'HH:mm:ss'Z'}");
    }

    /// <param name="operations">Approved charges and refunds, oldest first.</param>
    /// <param name="plantDiscrepancies">
    /// Writes a wrong amount for the first operation, repeats the second, leaves out the last and adds one that
    /// does not exist.
    /// </param>
    public static string Write(IReadOnlyList<(object Request, Operation Operation)> operations, bool plantDiscrepancies)
    {
        var lines = operations.Select(entry => ToLine(entry.Request, entry.Operation)).ToList();

        if (plantDiscrepancies && lines.Count >= 3)
        {
            lines.RemoveAt(lines.Count - 1);
            lines[0] = lines[0] with { Gross = lines[0].Gross - 1 };
            lines.Add(lines[1]);
            lines.Add(lines[1] with { Reference = "ch_unknown" });
        }

        return string.Join(
            '\n', ["gateway_reference,type,gross_amount,fee_amount,net_amount,currency,settled_at", .. lines]) + "\n";
    }

    private static Line ToLine(object request, Operation operation) => request is ChargeRequest
        ? new Line(operation.Id, "charge", operation.Amount, GetFee(operation.Amount), operation.Currency, operation.CreatedAt)
        : new Line(operation.Id, "refund", operation.Amount, 0, operation.Currency, operation.CreatedAt);

    private static long GetFee(long amount) => ((amount * ChargeFeeBasisPoints) + 5_000) / 10_000;
}
