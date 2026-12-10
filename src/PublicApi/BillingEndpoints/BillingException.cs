using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>The app cannot carry out a request; <see cref="StatusCode"/> is the 4xx (or 5xx) answered with <see cref="Exception.Message"/> as the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}
