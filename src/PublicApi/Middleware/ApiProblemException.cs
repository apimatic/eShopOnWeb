using System;

namespace Microsoft.eShopWeb.PublicApi.Middleware;

/// <summary>Raised when the app cannot carry out a request; answered with the given status and the reason.</summary>
public class ApiProblemException : Exception
{
    public int StatusCode { get; }

    public ApiProblemException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
