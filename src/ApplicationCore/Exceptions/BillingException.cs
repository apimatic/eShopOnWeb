using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    PlanUnavailable,
    EnrollmentRejected,
    EnrollmentPending,
    Unavailable,
    InvalidResponse
}

public sealed class BillingException(BillingFailure failure) : Exception
{
    public BillingFailure Failure { get; } = failure;
}
