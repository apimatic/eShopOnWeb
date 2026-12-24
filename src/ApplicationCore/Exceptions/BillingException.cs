using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { InvalidResponse, Unavailable, Timeout, Rejected }

public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure = BillingFailure.InvalidResponse)
    {
        Failure = failure;
    }
}
