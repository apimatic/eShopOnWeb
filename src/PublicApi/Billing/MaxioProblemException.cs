using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out, with the HTTP status and reason to answer.</summary>
public class MaxioProblemException : Exception
{
    public int StatusCode { get; }

    public MaxioProblemException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
