using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { Unavailable, Rejected, InvalidResponse }

public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, Exception? innerException = null)
        : base("Subscription billing failed.", innerException)
    {
        Failure = failure;
    }
}
