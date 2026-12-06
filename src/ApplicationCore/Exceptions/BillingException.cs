using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The app cannot carry out a billing request; carries the HTTP status and the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
