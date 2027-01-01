using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailureKind
{
    /// <summary>The subscription (or caller's customer) does not exist or is not the caller's.</summary>
    NotFound,
    /// <summary>The request named something this application does not offer.</summary>
    InvalidRequest,
    /// <summary>The billing provider refused the change for a business reason (safe to show).</summary>
    Rejected,
    /// <summary>Our quota with the provider is exhausted.</summary>
    Throttled,
    /// <summary>The provider did not answer in time / is unreachable and the outcome could not be established.</summary>
    Unavailable,
    /// <summary>The provider answered with something unusable, or refused our credentials/configuration.</summary>
    UpstreamFailure
}

/// <summary>Caller-safe failure from the subscription billing integration.</summary>
public class BillingException : Exception
{
    public BillingFailureKind Kind { get; }

    public BillingException(BillingFailureKind kind, string message, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
    }
}
