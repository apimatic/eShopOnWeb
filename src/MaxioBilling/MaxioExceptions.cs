using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Thrown when the Maxio integration is missing required configuration
/// (e.g. Maxio:ApiKey was never provided). Mapped to HTTP 503.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when the Maxio API responds with an error status. Carries the originating
/// HTTP status code and the error messages returned by Maxio.
/// </summary>
public class MaxioApiException : Exception
{
    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int statusCode, IEnumerable<string>? errors, string? operation = null)
        : base(BuildMessage(statusCode, errors, operation))
    {
        StatusCode = statusCode;
        Errors = (errors ?? Array.Empty<string>()).ToList();
    }

    private static string BuildMessage(int statusCode, IEnumerable<string>? errors, string? operation)
    {
        var errorList = errors as IReadOnlyList<string>;
        var details = errorList is { Count: > 0 }
            ? string.Join("; ", errorList)
            : "no error details returned";

        var prefix = operation is null ? "Maxio API request failed" : $"Maxio API request '{operation}' failed";
        return $"{prefix} with HTTP {statusCode}: {details}";
    }
}

/// <summary>
/// Thrown when the requested subscription plan does not exist (or is archived) in the
/// configured Maxio product family. Mapped to HTTP 404.
/// </summary>
public class PlanNotFoundException : Exception
{
    public PlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}