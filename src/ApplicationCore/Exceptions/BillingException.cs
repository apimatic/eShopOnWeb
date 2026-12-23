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

public sealed class BillingException : Exception
{
    public BillingError Error { get; }

    public BillingException(BillingError error) : base($"Subscription billing failed ({error}).")
    {
        Error = error;
    }
}
