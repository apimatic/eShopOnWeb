using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    UnknownPlan,
    Rejected,
    Unavailable,
    InvalidResponse
}

public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, Exception? innerException = null)
        : base($"Billing request failed: {failure}", innerException)
    {
        Failure = failure;
    }
}
