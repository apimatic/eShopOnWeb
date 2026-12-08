using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out; carries the HTTP status and a caller-safe reason.</summary>
public sealed class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
