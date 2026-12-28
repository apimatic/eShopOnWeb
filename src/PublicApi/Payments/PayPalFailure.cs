using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public enum PaymentFailureKind
{
    /// <summary>PayPal refused the request (declined card, invalid data...).</summary>
    Rejected,
    /// <summary>The request is not allowed in the current state of the order/payment.</summary>
    Conflict,
    NotFound,
    /// <summary>The caller asked for something that cannot be valid (amounts, keys...).</summary>
    Invalid,
    /// <summary>PayPal needs a shopper to approve in a browser. This integration does not support that.</summary>
    PayerActionRequired,
    /// <summary>PayPal (or the network) failed and the write may or may not have happened.</summary>
    UnknownOutcome,
    /// <summary>PayPal unreachable / our credentials refused: not the caller's fault.</summary>
    Unavailable
}

/// <summary>A PayPal or payment-rule failure, carrying only caller-safe text plus PayPal's correlation ids.</summary>
public sealed class PaymentException : Exception
{
    public PaymentFailureKind Kind { get; }
    public HttpStatusCode? PayPalStatus { get; }
    public string? DebugId { get; }
    public string? Issue { get; }
    public IReadOnlyList<string> Issues { get; }

    public PaymentException(PaymentFailureKind kind, string message, HttpStatusCode? payPalStatus = null,
        string? debugId = null, IReadOnlyList<string>? issues = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        PayPalStatus = payPalStatus;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
        Issue = Issues.Count > 0 ? Issues[0] : null;
    }

    public bool HasIssue(string fragment)
    {
        foreach (var i in Issues)
            if (i.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
