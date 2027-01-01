using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    UnknownPlan,
    Rejected,
    InProgress,
    Unavailable,
    InvalidResponse,
    Timeout
}

public class BillingException : Exception
{
    public BillingError Error { get; }

    public BillingException(BillingError error) : base(error.ToString())
    {
        Error = error;
    }
}
