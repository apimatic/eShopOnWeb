using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>An error the billing API answers to the caller with the given status and reason.</summary>
public class MaxioBillingException : Exception
{
    public int StatusCode { get; }

    public MaxioBillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
