using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiException : Exception
{
    internal MaxioApiException(string message, HttpStatusCode? statusCode = null, string? retryAfter = null)
        : base(message)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode? StatusCode { get; }
    public string? RetryAfter { get; }
}
