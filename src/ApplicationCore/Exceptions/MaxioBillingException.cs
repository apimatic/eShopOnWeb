using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>A billing request the app cannot carry out; carries the HTTP status to answer with and a caller-safe reason.</summary>
public class MaxioBillingException : Exception
{
    public int StatusCode { get; }

    public MaxioBillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
