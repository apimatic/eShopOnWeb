using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    UnknownPlan,
    Rejected,
    InvalidResponse,
    Unavailable,
    Timeout
}

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base($"Billing request failed ({failure}).")
    {
        Failure = failure;
    }
}
