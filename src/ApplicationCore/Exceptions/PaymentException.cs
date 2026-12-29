using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum PaymentFailureKind
{
    /// <summary>The request is not valid for the current state of the order/card.</summary>
    Conflict,
    /// <summary>The thing asked for does not exist (or is not the caller's).</summary>
    NotFound,
    /// <summary>The request is malformed.</summary>
    BadRequest,
    /// <summary>PayPal refused the operation for a reason the caller can act on (e.g. card declined).</summary>
    Rejected,
    /// <summary>PayPal needs the shopper to approve in a browser. Not supported here.</summary>
    PayerActionRequired,
    /// <summary>The authorization is too old to capture and cannot be renewed.</summary>
    AuthorizationExpired,
    /// <summary>The connection failed after PayPal may have acted: the outcome is unknown.</summary>
    OutcomeUnknown,
    /// <summary>PayPal (or our credentials for it) is unavailable.</summary>
    Unavailable
}

/// <summary>A payment failure with a caller-safe message. Never carries card data.</summary>
public class PaymentException : Exception
{
    public PaymentException(PaymentFailureKind kind, string message, string? code = null, string? debugId = null,
        Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
        Code = code;
        DebugId = debugId;
    }

    public PaymentFailureKind Kind { get; }
    /// <summary>PayPal issue/name (e.g. INSTRUMENT_DECLINED) when known.</summary>
    public string? Code { get; }
    /// <summary>PayPal debug id for support, when known.</summary>
    public string? DebugId { get; }
}
