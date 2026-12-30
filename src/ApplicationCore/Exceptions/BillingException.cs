using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    UnknownPlan,
    Rejected,
    Unavailable,
    Timeout,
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
