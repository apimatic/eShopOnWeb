using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Thrown when the Maxio API returns a non-success status code.
/// Error details follow the spec's error models (e.g. Error-List-Response: { "errors": [ "msg", ... ] }).
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string? responseBody)
        : base(BuildMessage(statusCode, errors, responseBody))
    {
        StatusCode = statusCode;
        Errors = errors;
        ResponseBody = responseBody;
    }

    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public string? ResponseBody { get; }

    private static string BuildMessage(int statusCode, IReadOnlyList<string> errors, string? responseBody)
    {
        var detail = errors.Count > 0 ? string.Join("; ", errors) : responseBody;
        return $"Maxio API request failed with status {statusCode}: {detail}";
    }
}