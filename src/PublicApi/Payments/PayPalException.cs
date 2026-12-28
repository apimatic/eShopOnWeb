using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A PayPal/provider failure already translated into something safe to show a caller or operator.</summary>
public class PayPalException : Exception
{
    public PayPalException(int httpStatus, string message, string? debugId = null, string? issue = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        HttpStatus = httpStatus; DebugId = debugId; Issue = issue; OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>Status to hand back to our own caller.</summary>
    public int HttpStatus { get; }
    public string? DebugId { get; }
    /// <summary>PayPal's issue code(s), e.g. INSTRUMENT_DECLINED.</summary>
    public string? Issue { get; }
    /// <summary>The write may or may not have reached PayPal (transport failure or unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }
    public bool IsClientError => HttpStatus is >= 400 and < 500;
}

/// <summary>A domain-level refusal (not found, wrong state, bad input) for our own caller.</summary>
public class PaymentApiException : Exception
{
    public PaymentApiException(int status, string message) : base(message) { Status = status; }
    public int Status { get; }
}
