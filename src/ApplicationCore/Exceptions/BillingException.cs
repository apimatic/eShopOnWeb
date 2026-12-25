using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { Upstream, Unavailable, Rejected, Unconfirmed }

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base("Subscription billing request failed.")
    {
        Failure = failure;
    }
}
