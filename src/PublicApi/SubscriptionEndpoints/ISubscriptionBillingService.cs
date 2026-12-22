using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBillingService
{
    /// <summary>Lists the subscription plans (Maxio products) in the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the given eShopOnWeb user to a plan. Ensures a Maxio customer exists
    /// (idempotently, keyed on the user's identity id) and returns the resulting subscription.
    /// If the user already has a live subscription to the plan, that subscription is
    /// returned with <see cref="SubscriptionOutcome.AlreadySubscribed"/> set instead of
    /// creating a duplicate.
    /// </summary>
    Task<SubscriptionOutcome> SubscribeAsync(string userName, string? planHandle, long? planId, CancellationToken cancellationToken = default);

    /// <summary>Lists all of the given user's subscriptions (including canceled ones).</summary>
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}

/// <param name="Subscription">The subscription that is now in place for the user.</param>
/// <param name="AlreadySubscribed">True when an existing live subscription was returned rather than a newly created one.</param>
public record SubscriptionOutcome(SubscriptionDto Subscription, bool AlreadySubscribed);