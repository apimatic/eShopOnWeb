using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A shopper's subscription as the billing provider reports it.
/// </summary>
/// <param name="Reference">The reference this application gave the subscription, if it created it.</param>
/// <param name="State">The provider's own state value, for example "active" or "past_due".</param>
/// <param name="IsEnded">True when the subscription is over for good, so the shopper may subscribe to the plan again.</param>
/// <param name="IsBeingCreated">True while the provider has not finished creating it. It can still disappear, so it proves nothing yet.</param>
/// <param name="NextBillingDate">When payment will next be attempted; null when no further charge is scheduled.</param>
public record CustomerSubscription(
    int Id,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsEnded,
    bool IsBeingCreated,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt);
