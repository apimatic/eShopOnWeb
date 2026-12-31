using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A shopper's subscription as the billing system currently reports it.
/// </summary>
public record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingAt)
{
    // States after which the shopper may subscribe to the same plan again. Every other state,
    // including one this code does not know, blocks a second subscription.
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public bool IsEnded => State is not null && EndedStates.Contains(State);

    public bool IsLiveFor(string planHandle) =>
        !IsEnded && string.Equals(PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The outcome of a subscribe request. <paramref name="Created"/> is false when the shopper already held the plan.
/// </summary>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);

/// <summary>
/// The shopper asking to subscribe.
/// </summary>
public record Subscriber(string UserName, string Email);

/// <summary>
/// What the billing system needs to open a customer record.
/// </summary>
public record BillingCustomerDetails(string Reference, string FirstName, string LastName, string Email);
