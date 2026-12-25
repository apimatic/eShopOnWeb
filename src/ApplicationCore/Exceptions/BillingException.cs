using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    InvalidPlan, IncompleteCatalog, Rejected, Unavailable, Timeout, InvalidResponse, Pending
}

public sealed class BillingException(BillingFailure failure) : Exception
{
    public BillingFailure Failure { get; } = failure;
}
