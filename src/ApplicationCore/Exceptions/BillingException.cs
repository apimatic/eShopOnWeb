using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    UnknownPlan,
    Rejected,
    Unavailable,
    Timeout,
    InvalidResponse
}

public class BillingException(BillingError error) : Exception(error.ToString())
{
    public BillingError Error { get; } = error;
}
