using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    InvalidResponse,
    Unavailable,
    Timeout,
    Rejected,
    Conflict
}

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure = BillingFailure.InvalidResponse)
        : base("Billing request failed.")
    {
        Failure = failure;
    }
}
