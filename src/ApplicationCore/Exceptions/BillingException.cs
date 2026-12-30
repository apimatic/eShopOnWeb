using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    UnknownPlan,
    Rejected,
    Pending,
    InvalidResponse,
    Unavailable
}

public sealed class BillingException(BillingFailure failure) : Exception
{
    public BillingFailure Failure { get; } = failure;
}
