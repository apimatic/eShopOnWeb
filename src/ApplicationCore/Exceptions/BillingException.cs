using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

// Codes are safe to return to the shopper. Never use provider error text here.
public enum BillingFailure
{
    PlanUnavailable, CatalogIncomplete, Conflict, InvalidResponse, Rejected, Unavailable, Timeout
}

public sealed class BillingException(BillingFailure failure) : Exception(failure.ToString())
{
    public BillingFailure Failure { get; } = failure;
}
