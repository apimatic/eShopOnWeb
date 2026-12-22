using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thrown when the Maxio API returns a non-success status code.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    /// <summary>
    /// The HTTP status code returned by the Maxio API.
    /// </summary>
    public int StatusCode { get; }

    /// <summary>
    /// The error messages reported by the Maxio API (may be empty).
    /// </summary>
    public IReadOnlyList<string> Errors { get; }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors)
    {
        return errors.Count > 0
            ? $"Maxio API request failed with status {statusCode}: {string.Join(" ", errors)}"
            : $"Maxio API request failed with status {statusCode}.";
    }
}

/// <summary>
/// Thrown when the Maxio integration is required but its configuration is incomplete.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}