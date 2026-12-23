using System;
using System.Net;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(
        string operation,
        HttpStatusCode? statusCode = null,
        Exception? innerException = null,
        IReadOnlyList<string>? errors = null)
        : base($"Maxio {operation} request failed{(statusCode.HasValue ? $" with HTTP {(int)statusCode.Value}" : string.Empty)}.", innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public HttpStatusCode? StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }
}

public sealed class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}
