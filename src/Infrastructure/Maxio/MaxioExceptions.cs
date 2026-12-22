using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio integration is missing required configuration.
/// Mapped to HTTP 503 by the PublicApi exception middleware.
/// </summary>
public class MaxioNotConfiguredException : Exception
{
    public MaxioNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when Maxio is configured but the requested catalog entity
/// (e.g. the configured product family) does not exist on the Maxio site.
/// Mapped to HTTP 503 by the PublicApi exception middleware.
/// </summary>
public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when the Maxio API returns a non-success HTTP status.
/// Mapped to HTTP 502 by the PublicApi exception middleware.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string path, IReadOnlyList<string> errors)
        : base(BuildMessage(statusCode, path, errors))
    {
        StatusCode = statusCode;
        Path = path;
        Errors = errors;
    }

    public int StatusCode { get; }

    public string Path { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// True when Maxio rejected the request because a unique reference value is already taken
    /// (HTTP 422). Used to make create calls idempotent under races.
    /// </summary>
    public bool IsDuplicateReference =>
        StatusCode == 422 &&
        Errors.Any(error => error.Contains("must be unique", StringComparison.OrdinalIgnoreCase));

    private static string BuildMessage(int statusCode, string path, IReadOnlyList<string> errors)
    {
        var detail = errors.Count > 0 ? string.Join("; ", errors) : "no error details returned";
        return $"Maxio API request to '{path}' failed with HTTP {statusCode}: {detail}";
    }
}