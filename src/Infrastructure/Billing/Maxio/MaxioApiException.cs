using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A non-success response from the Maxio API. Error models follow the Maxio OpenAPI
/// specification (e.g. the "errors" list in Error-List-Response).
/// </summary>
public class MaxioApiException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public string? RawBody { get; }

    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string>? errors = null, string? rawBody = null)
        : base(BuildMessage(statusCode, errors, rawBody))
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
        RawBody = rawBody;
    }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string>? errors, string? rawBody)
    {
        if (errors is { Count: > 0 })
        {
            return $"Maxio API request failed with {(int)statusCode}: {string.Join(" ", errors)}";
        }

        return $"Maxio API request failed with {(int)statusCode} {statusCode}.";
    }
}