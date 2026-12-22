using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// Thrown when the Maxio API returns an unexpected error response.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string path, IReadOnlyList<string>? errors, string? rawBody)
        : base(Describe(statusCode, path, errors, rawBody))
    {
        StatusCode = statusCode;
        Path = path;
        Errors = errors ?? Array.Empty<string>();
        RawBody = rawBody;
    }

    public HttpStatusCode StatusCode { get; }

    public string Path { get; }

    public IReadOnlyList<string> Errors { get; }

    public string? RawBody { get; }

    /// <summary>True when Maxio rejected the request because the supplied uniqueness_token was already used (HTTP 409).</summary>
    public bool IsDuplicateSubmission => StatusCode == HttpStatusCode.Conflict;

    private static string Describe(HttpStatusCode statusCode, string path, IReadOnlyList<string>? errors, string? rawBody)
    {
        var detail = errors is { Count: > 0 } ? string.Join(" ", errors) : rawBody;
        return $"Maxio API request to '{path}' failed with {(int)statusCode}: {detail}";
    }
}