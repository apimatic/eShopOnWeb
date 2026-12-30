using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    PlanUnavailable,
    Rejected,
    Unavailable,
    Timeout,
    InvalidResponse
}

public class BillingException(BillingFailure failure) : Exception($"Billing failed ({failure}).")
{
    public BillingFailure Failure { get; } = failure;
}
