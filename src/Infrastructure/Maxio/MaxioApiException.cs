using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, string? responseBody = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    public int StatusCode { get; }
    public string? ResponseBody { get; }
}

