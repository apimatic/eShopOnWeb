using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError
{
    InvalidPlan,
    SignupPending,
    Rejected,
    Unavailable,
    Timeout,
    InvalidResponse
}

public sealed class BillingException : Exception
{
    public BillingError Error { get; }
    public bool RequestDeclined { get; }

    public BillingException(BillingError error, bool requestDeclined = false) : base(error.ToString())
    {
        Error = error;
        RequestDeclined = requestDeclined;
    }
}
