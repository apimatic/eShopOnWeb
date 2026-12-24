using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { InvalidPlan, Rejected, Pending, Unavailable, Timeout, InvalidResponse }

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base("Subscription billing failed.")
    {
        Failure = failure;
    }
}
