using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A payment failure with a caller-safe message and the HTTP status it should surface as.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>PayPal's issue codes, used internally to classify (e.g. stale authorization).</summary>
    public string[] Issues { get; init; } = Array.Empty<string>();
    public string? DebugId { get; init; }
    /// <summary>True when a write may have happened at PayPal (connection dropped / timed out).</summary>
    public bool OutcomeUnknown { get; init; }

    public PaymentException(int statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}
