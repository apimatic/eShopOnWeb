using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum BillingFailure
{
    /// <summary>Caller sent something invalid (400).</summary>
    Invalid,
    /// <summary>Plan or subscription does not exist for this caller (404).</summary>
    NotFound,
    /// <summary>The request conflicts with current state (409).</summary>
    Conflict,
    /// <summary>The billing system refused the request as unprocessable (422).</summary>
    Rejected,
    /// <summary>The billing system is unavailable or misbehaving (502).</summary>
    Upstream,
    /// <summary>Rate limited by the billing system (503).</summary>
    Throttled,
    /// <summary>The billing system did not answer in time (504).</summary>
    Timeout,
}

/// <summary>A billing failure already translated to a caller-safe message.</summary>
public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }
}
