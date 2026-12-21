using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>An error returned by the Maxio Advanced Billing API.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? responseBody)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public string? ResponseBody { get; }

    /// <summary>
    /// Maxio enforces uniqueness of customer and subscription references (HTTP 422).
    /// A concurrent double-click therefore surfaces here; callers re-read by reference.
    /// </summary>
    public bool IsReferenceConflict => Errors.Any(e =>
        e.Contains("must be unique", StringComparison.OrdinalIgnoreCase) ||
        e.Contains("already been taken", StringComparison.OrdinalIgnoreCase));

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        var detail = errors.Count == 0 ? string.Empty : $": {string.Join("; ", errors)}";
        return $"Maxio Advanced Billing API returned {(int)statusCode} ({statusCode}){detail}";
    }
}

/// <summary>Configuration is incomplete; no request has been sent to Maxio.</summary>
public sealed class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(IReadOnlyList<string> missingKeys)
        : base($"Maxio configuration is incomplete. Missing required configuration keys: {string.Join(", ", missingKeys)}.")
    {
        MissingKeys = missingKeys;
    }

    public IReadOnlyList<string> MissingKeys { get; }
}
