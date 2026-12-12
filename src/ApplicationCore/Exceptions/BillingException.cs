using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>What kind of billing failure occurred; decides the HTTP status the caller sees.</summary>
public enum BillingErrorKind
{
    /// <summary>The caller asked for something invalid (e.g. a plan that is not offered). 400.</summary>
    InvalidRequest,

    /// <summary>The caller's identity could not be resolved to a shopper account. 401.</summary>
    UnknownShopper,

    /// <summary>The request conflicts with the shopper's current state, or the same request is in flight. 409.</summary>
    Conflict,

    /// <summary>The billing provider refused the request for a reason the caller can act on. 422.</summary>
    Rejected,

    /// <summary>The billing provider is misconfigured, rejected our credentials, or answered unreadably. 502.</summary>
    ProviderFailure,

    /// <summary>The billing provider is unreachable, throttling us, or the catalog read was incomplete. 503.</summary>
    ProviderUnavailable,

    /// <summary>The billing provider did not answer within the time budget. 504.</summary>
    ProviderTimeout,
}

/// <summary>
/// A billing failure carrying a caller-safe message. Never carries provider credentials or raw SDK messages.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public BillingErrorKind Kind { get; }

    public int StatusCode => Kind switch
    {
        BillingErrorKind.InvalidRequest => 400,
        BillingErrorKind.UnknownShopper => 401,
        BillingErrorKind.Conflict => 409,
        BillingErrorKind.Rejected => 422,
        BillingErrorKind.ProviderFailure => 502,
        BillingErrorKind.ProviderUnavailable => 503,
        BillingErrorKind.ProviderTimeout => 504,
        _ => 500,
    };
}
