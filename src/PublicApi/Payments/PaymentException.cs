using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure the API reports to the caller with a safe message and a stable code.</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, string? debugId = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>PayPal's correlation id (safe to show to an operator).</summary>
    public string? DebugId { get; }
    /// <summary>True when a write may have reached PayPal although no usable answer came back.</summary>
    public bool OutcomeUnknown { get; }
    /// <summary>PayPal issue code (e.g. INSTRUMENT_DECLINED) when PayPal supplied one.</summary>
    public string? Issue { get; init; }

    public static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
}
