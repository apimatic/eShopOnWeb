using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(string operation, HttpStatusCode statusCode)
        : base($"The Maxio Billing API operation '{operation}' failed with HTTP {(int)statusCode}.")
    {
        Operation = operation;
        StatusCode = statusCode;
    }

    public string Operation { get; }
    public HttpStatusCode StatusCode { get; }
}
