using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Raised when the Maxio Billing API returns a non-success status code.
/// Carries the originating status code and the API's validation/error messages.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string? responseBody = null)
        : base(BuildMessage(statusCode, errors))
    {
        StatusCode = statusCode;
        Errors = errors;
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public string? ResponseBody { get; }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors)
    {
        return errors.Count > 0
            ? $"Maxio API request failed with {(int)statusCode}: {string.Join("; ", errors)}"
            : $"Maxio API request failed with {(int)statusCode} {statusCode}.";
    }
}

/// <summary>
/// Raised when the requested subscription plan does not exist (or is archived)
/// in the configured Maxio product family.
/// </summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string identifier)
        : base($"Subscription plan '{identifier}' was not found in the configured Maxio product family.")
    {
        Identifier = identifier;
    }

    public string Identifier { get; }
}