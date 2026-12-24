using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    PlanNotFound,
    Rejected,
    NotProcessed,
    EnrollmentUnconfirmed,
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
