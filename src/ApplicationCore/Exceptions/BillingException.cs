using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    PlanUnavailable,
    Rejected,
    Pending,
    Unavailable,
    Timeout,
    InvalidResponse
}

public sealed class BillingException(BillingFailure failure) : Exception(failure.ToString())
{
    public BillingFailure Failure { get; } = failure;
}
