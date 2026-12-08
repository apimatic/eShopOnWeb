using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A failure the endpoint reports with an HTTP status and a caller-safe reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
