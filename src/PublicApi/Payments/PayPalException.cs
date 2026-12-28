using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public enum PayPalFailure
{
    /// <summary>PayPal rejected the request (declined, invalid, state conflict): the caller can act on it.</summary>
    Rejected,
    NotFound,
    /// <summary>A shopper has to approve in a browser (3DS etc.). Not supported by this API.</summary>
    ShopperActionRequired,
    /// <summary>The authorization has expired and cannot be renewed.</summary>
    AuthorizationNotRenewable,
    /// <summary>PayPal is down, credentials were refused, or the response was unreadable.</summary>
    Unavailable,
    /// <summary>The connection died after the write may have landed.</summary>
    UnknownOutcome
}

public class PayPalException : Exception
{
    public PayPalException(PayPalFailure failure, string message, int? httpStatus = null, string? debugId = null,
        IReadOnlyList<string>? issues = null, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
        HttpStatus = httpStatus;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public PayPalFailure Failure { get; }
    public int? HttpStatus { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
}

/// <summary>An application-level rule violation (wrong state, not yours, over-refund...).</summary>
public class PaymentRuleException : Exception
{
    public PaymentRuleException(int statusCode, string message) : base(message) => StatusCode = statusCode;
    public int StatusCode { get; }
}
