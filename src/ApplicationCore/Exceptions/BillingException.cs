using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    UnknownPlan,
    Rejected,
    Pending,
    Unavailable,
    Timeout,
    InvalidResponse
}

public class BillingException : Exception
{
    public BillingError Error { get; }

    public BillingException(BillingError error) : base(error.ToString())
    {
        Error = error;
    }
}
