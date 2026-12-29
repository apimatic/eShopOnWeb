using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure at the payment boundary, already phrased for the caller (no SDK or framework text).</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, string? debugId = null,
        string? issues = null, bool unknownOutcome = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
        Issues = issues;
        UnknownOutcome = unknownOutcome;
    }

    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>PayPal correlation id, when PayPal supplied one.</summary>
    public string? DebugId { get; }
    /// <summary>PayPal issue codes (comma separated), when PayPal supplied them.</summary>
    public string? Issues { get; }
    /// <summary>True when the write may have been carried out although no answer was read.</summary>
    public bool UnknownOutcome { get; }

    public bool HasIssue(params string[] fragments)
    {
        if (string.IsNullOrEmpty(Issues) && string.IsNullOrEmpty(Code)) return false;
        foreach (var f in fragments)
            if ((Issues ?? string.Empty).Contains(f, StringComparison.OrdinalIgnoreCase) ||
                Code.Contains(f, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
