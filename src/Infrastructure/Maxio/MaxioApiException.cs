using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? responseBody, string? requestPath)
        : base(BuildMessage(statusCode, errors, responseBody))
    {
        StatusCode = statusCode;
        Errors = errors;
        ResponseBody = responseBody;
        RequestPath = requestPath;
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string? ResponseBody { get; }
    public string? RequestPath { get; }

    public bool IsDuplicateReference =>
        StatusCode == HttpStatusCode.UnprocessableEntity &&
        Errors.Any(error =>
            error.Contains("must be unique", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("reference", StringComparison.OrdinalIgnoreCase));

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? responseBody)
    {
        if (errors.Count > 0)
        {
            return $"Maxio API request failed with status {(int)statusCode}: {string.Join("; ", errors)}";
        }

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            return $"Maxio API request failed with status {(int)statusCode}.";
        }

        return $"Maxio API request failed with status {(int)statusCode}.";
    }
}
