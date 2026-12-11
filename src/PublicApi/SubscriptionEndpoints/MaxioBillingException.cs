using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A billing failure already translated into a caller-safe message and the HTTP status the caller should see.</summary>
public class MaxioBillingException : Exception
{
    public int StatusCode { get; }

    public MaxioBillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
