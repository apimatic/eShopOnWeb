using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio settings are missing. Never contains a credential value.
/// </summary>
public sealed class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// A failed Maxio API call. Only the HTTP status, path and Maxio's own error text
/// are retained; request bodies and credentials are never included.
/// </summary>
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
