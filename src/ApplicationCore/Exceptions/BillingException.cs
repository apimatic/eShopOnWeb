using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    PlanUnavailable,
    Rejected,
    Unavailable,
    InvalidResponse
}

public sealed class BillingException : Exception
{
    public BillingError Error { get; }

    public BillingException(BillingError error) : base(error.ToString())
    {
        Error = error;
    }
}
