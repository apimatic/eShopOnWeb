using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public enum BillingFailure
{
    UnknownPlan,
    ClosedSubscription,
    Rejected,
    Unavailable,
    InvalidResponse
}

public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base(failure.ToString())
    {
        Failure = failure;
    }
}
