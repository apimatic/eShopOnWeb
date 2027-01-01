using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    UnknownPlan,
    Rejected,
    InProgress,
    Unavailable,
    Timeout,
    InvalidResponse
}

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base(failure.ToString())
    {
        Failure = failure;
    }
}
