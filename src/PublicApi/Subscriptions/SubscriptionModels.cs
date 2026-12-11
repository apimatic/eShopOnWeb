using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string Name, string? Description, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int? Id,
    string PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    string Reference);

public record SubscribeResult(SubscriptionDto Subscription, bool Created);

public record MySubscriptionsResult(IReadOnlyList<SubscriptionDto> Subscriptions);

/// <summary>A failure the endpoint maps to an HTTP status.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(HttpStatusCode status, string message, Exception? inner = null, bool outcomeUnknown = false)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    public HttpStatusCode Status { get; }
    /// <summary>The Maxio write may or may not have happened.</summary>
    public bool OutcomeUnknown { get; }
}
