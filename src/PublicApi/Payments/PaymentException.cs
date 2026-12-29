using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A payment failure that is safe to show to the caller (never carries card data or SDK internals).</summary>
public class PaymentException : Exception
{
    public PaymentException(int httpStatus, string message, string? code = null, bool outcomeUnknown = false, bool definitive = false, Exception? inner = null)
        : base(message, inner)
    {
        HttpStatus = httpStatus;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
        Definitive = definitive;
    }

    public int HttpStatus { get; }
    public string? Code { get; }

    /// <summary>A write was sent but we never saw PayPal's answer: it may or may not have taken effect.</summary>
    public bool OutcomeUnknown { get; }

    /// <summary>PayPal answered with a refusal: the write did not take effect and a new attempt is a fresh act.</summary>
    public bool Definitive { get; }
}
