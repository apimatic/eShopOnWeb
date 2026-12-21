using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thrown when the Maxio integration has not been configured (missing API key,
/// site subdomain, product family handle, or an unsupported/invalid setting).
/// Mapped to HTTP 503 by the subscription endpoints.
/// </summary>
public class MaxioNotConfiguredException : Exception
{
    public MaxioNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when a Maxio API call returns a non-success HTTP status. The original
/// status code and the error messages parsed from the Maxio error response body
/// (see the error models in the Maxio OpenAPI specification) are preserved.
/// </summary>
public class MaxioApiException : Exception
{
    /// <summary>The HTTP status code returned by the Maxio API.</summary>
    public int StatusCode { get; }

    /// <summary>Error messages parsed from the Maxio response body, when available.</summary>
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? responseBody)
        : base(BuildMessage(statusCode, errors, responseBody))
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors, string? responseBody)
    {
        if (errors.Count > 0)
        {
            return $"Maxio API request failed with HTTP {statusCode}: {string.Join("; ", errors)}";
        }

        var detail = string.IsNullOrWhiteSpace(responseBody) ? "no response body" : Truncate(responseBody!, 500);
        return $"Maxio API request failed with HTTP {statusCode}: {detail}";
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
}

/// <summary>
/// Thrown when the requested subscription plan (product) cannot be found within the
/// configured Maxio product family. Mapped to HTTP 400 by the subscription endpoints.
/// </summary>
public class MaxioPlanNotFoundException : Exception
{
    public MaxioPlanNotFoundException(string planIdentifier)
        : base($"Subscription plan '{planIdentifier}' was not found in the configured Maxio product family.")
    {
    }
}