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

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure = BillingFailure.InvalidResponse) : base(failure.ToString())
    {
        Failure = failure;
    }
}
