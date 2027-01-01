using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    UnknownPlan,
    Rejected,
    Unavailable,
    InvalidResponse
}

public class BillingException(BillingError error) : Exception
{
    public BillingError Error { get; } = error;
}
