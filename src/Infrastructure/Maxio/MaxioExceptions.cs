using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Base class for all errors raised by the Maxio integration.
/// </summary>
public abstract class MaxioException : Exception
{
    protected MaxioException(string message) : base(message)
    {
    }

    protected MaxioException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// A Maxio API request failed. The status code and the parsed error messages come from the
/// Maxio error response models defined in the OpenAPI specification (errors/Error-List-Response
/// and errors/Error-Array-Map-Response).
/// </summary>
public class MaxioApiException : MaxioException
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? rawBody)
        : base(BuildMessage(statusCode, errors, rawBody))
    {
        StatusCode = statusCode;
        Errors = errors;
        RawBody = rawBody;
    }

    /// <summary>The HTTP status code returned by Maxio.</summary>
    public int StatusCode { get; }

    /// <summary>The error messages parsed out of the Maxio error payload, when available.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>The raw (untruncated) response body, for diagnostics.</summary>
    public string? RawBody { get; }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors, string? rawBody)
    {
        if (errors.Count > 0)
        {
            return $"Maxio API request failed with status {(int)statusCode}: {string.Join(" ", errors)}";
        }

        var body = string.IsNullOrWhiteSpace(rawBody) ? "" : $" Response: {Truncate(rawBody!, 500)}";
        return $"Maxio API request failed with status {(int)statusCode}.{body}";
    }

    internal static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
}

/// <summary>
/// The Maxio integration is missing required configuration (API key, subdomain/base URL).
/// </summary>
public class MaxioConfigurationException : MaxioException
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// The requested subscription plan (product) or price point does not exist on the
/// configured Maxio site, or is archived.
/// </summary>
public class MaxioPlanNotFoundException : MaxioException
{
    public MaxioPlanNotFoundException(string identifier)
        : base($"Subscription plan '{identifier}' was not found on the configured Maxio site, or is archived.")
    {
        Identifier = identifier;
    }

    public string Identifier { get; }
}