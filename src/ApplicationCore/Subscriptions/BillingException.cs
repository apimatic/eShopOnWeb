using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public enum BillingFailureKind
{
    /// <summary>The caller asked for something invalid (e.g. a plan this shop does not offer).</summary>
    InvalidRequest,
    /// <summary>The subscription is not one the caller holds.</summary>
    NotFound,
    /// <summary>The billing provider refused the change (validation).</summary>
    Rejected,
    /// <summary>The billing provider is unreachable, slow, throttled or misconfigured; not the caller's fault.</summary>
    Unavailable
}

/// <summary>The one failure type the subscription service surfaces; carries only caller-safe text.</summary>
public class BillingException : Exception
{
    public BillingFailureKind Kind { get; }

    public BillingException(BillingFailureKind kind, string message, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
    }
}
