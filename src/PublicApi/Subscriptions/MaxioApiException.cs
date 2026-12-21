using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// An error returned by the Maxio Billing API. The upstream status code is preserved so
/// callers can distinguish a duplicate submission (409) from a validation failure (422).
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string path)
        : base($"Maxio API {path} returned {(int)statusCode} ({statusCode}): {string.Join(" | ", errors)}")
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public bool IsConflict => StatusCode == HttpStatusCode.Conflict;
}

/// <summary>
/// The requested plan is not part of the configured Maxio product family.
/// </summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' is not available.")
    {
    }
}
