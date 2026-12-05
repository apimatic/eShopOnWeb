using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>An application-level refusal carrying the HTTP status and a caller-safe reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}
