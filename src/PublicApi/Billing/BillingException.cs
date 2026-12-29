using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingFailure
{
    InvalidPlan,
    NotFound,
    Rejected,
    Unavailable
}

/// <summary>Caller-safe failure raised by the billing service; never carries SDK text.</summary>
public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }
}
