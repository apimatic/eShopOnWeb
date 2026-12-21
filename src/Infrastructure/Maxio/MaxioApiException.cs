using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>A non-success response from the Maxio Advanced Billing API.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message, string path)
        : base(message)
    {
        StatusCode = statusCode;
        Path = path;
    }

    public HttpStatusCode StatusCode { get; }
    public string Path { get; }
}
