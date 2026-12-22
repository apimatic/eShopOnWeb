using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// A subscribable plan exposed by the configured Maxio product family.
/// </summary>
public sealed record SubscriptionPlan(
    int Id,
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool IsTaxable);

/// <summary>
/// The plans currently offered for subscription.
/// </summary>
public sealed record SubscriptionPlanList(
    string ProductFamilyHandle,
    string? ProductFamilyName,
    IReadOnlyList<SubscriptionPlan> Plans);

/// <summary>
/// A shopper's subscription as held by Maxio.
/// </summary>
public sealed record UserSubscription(
    int SubscriptionId,
    string State,
    string? Reference,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? NextBillingAt,
    SubscriptionPlan Plan);

/// <summary>
/// The outcome of a subscribe request. <see cref="Created"/> is false when an
/// existing (non-terminal) subscription for the same plan was returned instead
/// of creating a duplicate — the idempotency guarantee for repeated clicks.
/// </summary>
public sealed record SubscriptionSignupResult(UserSubscription Subscription, bool Created);

/// <summary>
/// All subscriptions held by the shopper's Maxio customer. The customer is null
/// when the shopper does not have a Maxio customer yet (i.e. never subscribed).
/// </summary>
public sealed record MySubscriptions(
    string? CustomerReference,
    string? CustomerEmail,
    IReadOnlyList<UserSubscription> Subscriptions);

/// <summary>
/// Subscription billing against Maxio Advanced Billing: lists the plans of the
/// configured product family, subscribes the authenticated shopper (ensuring an
/// idempotent Maxio customer + subscription), and lists the shopper's
/// subscriptions. Maxio is the system of record — no local persistence is
/// required, and the flow survives application restarts.
/// </summary>
public interface IMaxioSubscriptionService
{
    Task<SubscriptionPlanList> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user, then subscribes
    /// them to the given plan (by stable handle or by numeric id). Repeated
    /// calls for the same plan return the existing subscription instead of
    /// creating a duplicate.
    /// </summary>
    /// <param name="username">The eShopOnWeb user name from the JWT.</param>
    /// <param name="planHandle">Stable Maxio handle of the plan to subscribe to.</param>
    /// <param name="planId">Numeric Maxio id of the plan (alternative to handle).</param>
    /// <exception cref="SubscriptionPlanNotFoundException">The plan does not exist in the configured product family.</exception>
    Task<SubscriptionSignupResult> SubscribeAsync(
        string username,
        string? planHandle,
        int? planId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every subscription held by the user's Maxio customer. Does not
    /// create a customer when the user has never subscribed.
    /// </summary>
    /// <param name="username">The eShopOnWeb user name from the JWT.</param>
    Task<MySubscriptions> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default);
}