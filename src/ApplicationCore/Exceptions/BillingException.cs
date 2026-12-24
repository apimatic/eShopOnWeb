using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    UnknownPlan,
    Conflict,
    Rejected,
    Unavailable,
    InvalidResponse,
    Timeout
}

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base(failure.ToString())
    {
        Failure = failure;
    }
}
