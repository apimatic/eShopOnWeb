using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when the Maxio (Advanced Billing) API returns a non-success response.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message)
        : this(statusCode, message, Array.Empty<string>())
    {
    }

    public MaxioApiException(int statusCode, string message, IReadOnlyList<string>? errors)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    /// <summary>The HTTP status code returned by the Maxio API.</summary>
    public int StatusCode { get; }

    /// <summary>Error messages returned by the Maxio API, when available.</summary>
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// Thrown when the Maxio integration is invoked but required configuration
/// (API key / site) is missing.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}