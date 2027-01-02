using System.Diagnostics;

namespace PaymentsLedger.Infrastructure.Telemetry;

public static class Tracing
{
    /// <summary>The id of the payment or refund. Finds every trace about it, including later checks.</summary>
    public const string OperationId = "payments_ledger.operation.id";

    /// <summary>The message header with the trace context, in the W3C format.</summary>
    public const string ParentHeader = "traceparent";

    public static readonly ActivitySource Source = new("PaymentsLedger");

    /// <returns>An empty context, which starts a new trace, if there is nothing valid to continue.</returns>
    public static ActivityContext Parse(string? traceParent) =>
        ActivityContext.TryParse(traceParent, null, isRemote: true, out var context) ? context : default;

    /// <summary>Records only the type: a message may contain data that does not belong in a trace.</summary>
    public static void SetError(this Activity? activity, Exception exception)
    {
        activity?.SetStatus(ActivityStatusCode.Error);
        activity?.SetTag("error.type", exception.GetType().FullName);
    }
}
