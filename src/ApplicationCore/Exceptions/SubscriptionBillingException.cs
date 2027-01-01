using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    PlanUnavailable,
    Rejected,
    InProgress,
    Unavailable,
    InvalidResponse
}

public class SubscriptionBillingException(BillingFailure failure) : Exception
{
    public BillingFailure Failure { get; } = failure;
}
