using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Thrown when the Maxio integration is missing required configuration
/// (API key, site subdomain/base URL, or product family handle).
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when a requested subscription plan does not exist in the
/// configured Maxio product family.
/// </summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when the Maxio API returns a non-success response.
/// <see cref="StatusCode"/> is the HTTP status returned by Maxio and
/// <see cref="Errors"/> contains the error messages from the response body.
/// </summary>
public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IReadOnlyList<string> errors)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors)
    {
        var details = errors is { Count: > 0 }
            ? string.Join(" ", errors)
            : "The Maxio API returned an error.";

        return $"Maxio API request failed with status {statusCode}: {details}";
    }
}