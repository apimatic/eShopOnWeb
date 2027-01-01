using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    PlanUnavailable,
    Rejected,
    Conflict,
    Unavailable,
    Timeout,
    InvalidResponse
}

public sealed class BillingException(BillingError error) : Exception
{
    public BillingError Error { get; } = error;
}
