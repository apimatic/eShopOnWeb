using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    InvalidPlan,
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
