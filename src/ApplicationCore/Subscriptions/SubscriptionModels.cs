using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>A plan the shop offers (a product in the configured billing product family).</summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    decimal Price,
    int? Interval,
    string? IntervalUnit);

/// <summary>The plans the shop offers. <see cref="Truncated"/> is true when the list was cut short.</summary>
public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

/// <summary>A shopper's subscription as the billing system holds it right now.</summary>
public record UserSubscription(
    long SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

/// <summary>Who the shopper is: the stable reference plus the details a billing customer needs.</summary>
public record SubscriberIdentity(string Reference, string Email, string FirstName, string LastName);

public enum SubscriptionFailureKind
{
    /// <summary>The plan handle is not one of the plans on offer (caller's fault).</summary>
    InvalidPlan,
    /// <summary>The subscription does not exist or is not the caller's.</summary>
    NotFound,
    /// <summary>The subscription is in a state that does not allow the change.</summary>
    Conflict,
    /// <summary>The billing system did not answer (timeout, connection, 5xx).</summary>
    ProviderUnavailable,
    /// <summary>The billing system answered with something we cannot use.</summary>
    ProviderError
}

public class SubscriptionException : Exception
{
    public SubscriptionFailureKind Kind { get; }

    public SubscriptionException(SubscriptionFailureKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}
