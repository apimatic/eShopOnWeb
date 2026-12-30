using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The single failure type of the subscription billing feature. <see cref="StatusCode"/> is the HTTP status the
/// caller receives; <see cref="Message"/> is caller-safe (no SDK type names, URLs or secrets).
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(
        HttpStatusCode statusCode,
        string code,
        string message,
        IReadOnlyList<string>? details = null,
        HttpStatusCode? providerStatusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
        Details = details ?? Array.Empty<string>();
        ProviderStatusCode = providerStatusCode;
    }

    /// <summary>The HTTP status the API caller receives.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>A stable, machine-readable error code (e.g. <c>plan_not_found</c>, <c>outcome_unknown</c>).</summary>
    public string Code { get; }

    /// <summary>Caller-safe detail lines, e.g. the provider's validation messages.</summary>
    public IReadOnlyList<string> Details { get; }

    /// <summary>The billing provider's own HTTP status, when it answered.</summary>
    public HttpStatusCode? ProviderStatusCode { get; }

    public static SubscriptionBillingException PlanNotFound(string planHandle) =>
        new(HttpStatusCode.BadRequest, "plan_not_found", $"'{planHandle}' is not an available subscription plan.");

    public static SubscriptionBillingException SubscriptionNotFound(int subscriptionId) =>
        new(HttpStatusCode.NotFound, "subscription_not_found", $"Subscription {subscriptionId} was not found for the current user.");

    public static SubscriptionBillingException OutcomeUnknown(string action, Exception? inner = null) =>
        new(HttpStatusCode.GatewayTimeout, "outcome_unknown",
            $"The billing provider did not confirm the {action}. It may or may not have taken effect; check your subscriptions before retrying.",
            innerException: inner);

    public static SubscriptionBillingException ListTooLarge(string what) =>
        new(HttpStatusCode.ServiceUnavailable, "result_truncated",
            $"The billing provider returned more {what} than can be checked safely; the request was not carried out.");
}
