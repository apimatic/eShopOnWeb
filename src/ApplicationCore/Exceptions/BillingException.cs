using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    UnknownPlan,
    Rejected,
    Unavailable,
    InvalidResponse,
    Timeout
}

public sealed class BillingException(BillingFailure failure) : Exception("Subscription billing failed.")
{
    public BillingFailure Failure { get; } = failure;
}
