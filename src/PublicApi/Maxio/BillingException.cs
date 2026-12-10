using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The app cannot carry out a billing request. Answered as <see cref="StatusCode"/> with the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
