using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// The signed-in eShopOnWeb user, as far as billing needs to know them.
/// </summary>
public record Shopper(string UserName, string Email)
{
    /// <summary>
    /// The stable key under which this shopper is known to the billing provider. It is derived from the
    /// user name rather than the identity id so that it survives a re-created identity store.
    /// </summary>
    public string BillingReference => $"eshop:{UserName.ToLowerInvariant()}";
}

public record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="Plans">The plans the shopper can subscribe to.</param>
/// <param name="Truncated">True when the catalog was larger than the read limit, so plans are missing.</param>
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public record CustomerSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt)
{
    // Any other state, including one this code does not know yet, counts as an existing subscription
    // so that an unrecognised state can never lead to a shopper being billed twice.
    private static readonly HashSet<string> EndedStates =
        new(StringComparer.OrdinalIgnoreCase) { "canceled", "expired", "failed_to_create", "trial_ended" };

    public bool IsLive => !HasEnded(State);

    public static bool HasEnded(string? state) => state is not null && EndedStates.Contains(state);
}

/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">False when the shopper already held it and nothing new was created.</param>
public record SubscribeResult(CustomerSubscription Subscription, bool Created);
