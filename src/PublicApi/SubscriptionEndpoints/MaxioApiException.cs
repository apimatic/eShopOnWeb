using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A non-success response from the Maxio Advanced Billing API. Error payloads follow
/// the error schemas published in the Maxio OpenAPI specification (errors/Error-List-Response
/// and errors/Customer-Error-Response): "errors" can be an array of strings or a map
/// of field names to messages.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string requestPath)
        : base(BuildMessage(statusCode, errors, requestPath))
    {
        StatusCode = statusCode;
        Errors = errors;
        RequestPath = requestPath;
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string RequestPath { get; }

    /// <summary>
    /// Maxio enforces reference uniqueness on customers and subscriptions. When a concurrent
    /// request wins the race we can safely re-read the existing record instead of failing.
    /// </summary>
    public bool IsReferenceConflict =>
        StatusCode == HttpStatusCode.UnprocessableEntity &&
        Errors.Any(e => e.Contains("reference", StringComparison.OrdinalIgnoreCase));

    public string ToPublicMessage()
    {
        var detail = string.Join(" | ", Errors.Take(3));
        return string.IsNullOrWhiteSpace(detail)
            ? $"Maxio API returned {(int)StatusCode}."
            : $"Maxio API returned {(int)StatusCode}: {detail}";
    }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors, string requestPath)
    {
        var detail = string.Join(" | ", errors.Take(3));
        return $"Maxio request '{requestPath}' failed with status {(int)statusCode}. {detail}".Trim();
    }
}
