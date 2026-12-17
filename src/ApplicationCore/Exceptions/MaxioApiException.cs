using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    public MaxioApiException(string message, int statusCode) : base(message)
    {
        StatusCode = statusCode;
    }

    public MaxioApiException(string message, int statusCode, Exception innerException) : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}
