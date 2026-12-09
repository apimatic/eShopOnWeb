using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A failure the endpoint reports to the caller with a status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
