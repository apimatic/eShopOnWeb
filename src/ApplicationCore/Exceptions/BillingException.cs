using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    PlanUnavailable,
    Rejected,
    Unavailable,
    InvalidResponse,
    Timeout
}

public sealed class BillingException(BillingFailure failure) : Exception
{
    public BillingFailure Failure { get; } = failure;
}
