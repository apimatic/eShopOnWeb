using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    InvalidPlan,
    Rejected,
    Pending,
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
