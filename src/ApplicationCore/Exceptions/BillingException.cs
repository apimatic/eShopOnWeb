using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { InvalidResponse, Unavailable, Timeout, Rejected, Pending }

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base($"Subscription billing: {failure}")
    {
        Failure = failure;
    }
}
