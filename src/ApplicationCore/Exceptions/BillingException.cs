using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { Unavailable, InvalidResponse, Rejected, Conflict }

public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base("Subscription billing failed.")
    {
        Failure = failure;
    }
}
