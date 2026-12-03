using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The billing feature cannot carry out a request; carries the 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
