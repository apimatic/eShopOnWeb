using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum PaymentFailure
{
    Invalid,        // 400 - the request itself is wrong
    NotFound,       // 404
    Conflict,       // 409 - wrong state for this action
    Declined,       // 422 - PayPal / issuer refused the payment or card
    ActionRequired, // 422 - needs a browser approval; not supported
    Upstream        // 502 - PayPal unavailable / unexpected answer
}

/// <summary>A payment failure with a caller-safe message (never contains card data).</summary>
public class PaymentException : Exception
{
    public PaymentFailure Failure { get; }

    public PaymentException(PaymentFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }
}
