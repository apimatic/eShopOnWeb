using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    PlanUnavailable, CatalogIncomplete, Rejected, Conflict, Pending, InvalidResponse, Unavailable, Timeout
}

public sealed class BillingException(BillingFailure failure) : Exception
{
    public BillingFailure Failure { get; } = failure;
    public bool Refused { get; init; }
}
