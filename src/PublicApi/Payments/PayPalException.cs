using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure talking to PayPal, or a refusal by the payment rules, in caller-safe terms.</summary>
public class PaymentException : Exception
{
    public PaymentException(int httpStatus, string code, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        HttpStatus = httpStatus;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>The HTTP status this should surface as.</summary>
    public int HttpStatus { get; }
    public string Code { get; }
    /// <summary>True when the write may or may not have reached PayPal.</summary>
    public bool OutcomeUnknown { get; }
    /// <summary>The PayPal status code when this wraps a PayPal answer.</summary>
    public int? PayPalStatus { get; init; }
    /// <summary>PayPal's issue codes (e.g. INSTRUMENT_DECLINED, AUTHORIZATION_VOIDED).</summary>
    public string? PayPalIssues { get; init; }
    public string? DebugId { get; init; }
}
