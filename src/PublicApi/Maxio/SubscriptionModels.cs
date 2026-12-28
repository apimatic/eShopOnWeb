using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit);

public record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

/// <summary>Plans plus a flag the caller can act on when the list was cut short by the page cap.</summary>
public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionList(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated);

public enum SubscriptionFailure
{
    InvalidPlan,
    NotFound,
    Rejected,
    Unavailable,
    Timeout,
    Upstream,
}

/// <summary>The single failure type the rest of the app sees from the Maxio boundary. Message is caller-safe.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public HttpStatusCode? ProviderStatus { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, HttpStatusCode? providerStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        ProviderStatus = providerStatus;
    }
}
