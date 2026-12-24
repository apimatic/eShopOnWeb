using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { Unavailable, InvalidResponse, Rejected, Conflict }

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base($"Subscription billing error: {failure}")
    {
        Failure = failure;
    }
}
