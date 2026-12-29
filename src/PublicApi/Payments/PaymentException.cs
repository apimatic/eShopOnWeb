using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A payment failure translated into something a caller can act on. Never carries card data or SDK/framework messages.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(int status, string code, string message, string? debugId = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }
    public string Code { get; }
    /// <summary>PayPal's correlation id (debug_id) when it gave one.</summary>
    public string? DebugId { get; }
    /// <summary>The connection failed after PayPal may have acted. The request is safe to repeat (PayPal-Request-Id is deterministic).</summary>
    public bool OutcomeUnknown { get; }
}
