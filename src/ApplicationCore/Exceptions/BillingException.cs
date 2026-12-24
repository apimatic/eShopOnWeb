using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { UnknownPlan, Unavailable, InvalidResponse, Timeout, Conflict, Rejected }

public sealed class BillingException(BillingFailure failure) : Exception
{
    public BillingFailure Failure { get; } = failure;
}
