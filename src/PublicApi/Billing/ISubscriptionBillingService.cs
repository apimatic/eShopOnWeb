using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing. The billing provider (Maxio Advanced Billing) is the system of record:
/// nothing here is stored locally, every answer is read from the provider.
/// Failures surface as <see cref="SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans offered: the non-archived products of the configured product family.</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>Every subscription the subscriber's billing customer holds (any state). Never creates a customer.</summary>
    Task<SubscriptionList> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a billing customer exists for the subscriber and subscribes it to <paramref name="planHandle"/>.
    /// Idempotent: when the subscriber already holds a live subscription to that plan, that subscription is
    /// returned and nothing new is created.
    /// </summary>
    Task<SubscriptionChange> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken);

    /// <summary>Moves one of the subscriber's subscriptions to <paramref name="planHandle"/>, effective immediately.</summary>
    Task<SubscriptionChange> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string planHandle, CancellationToken cancellationToken);

    /// <summary>Cancels one of the subscriber's subscriptions immediately.</summary>
    Task<SubscriptionChange> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken cancellationToken);
}

/// <summary>
/// The eShopOnWeb user as the billing provider sees it. <see cref="Reference"/> is the stable, never-changing
/// key that ties the user to exactly one billing customer.
/// </summary>
public sealed record Subscriber(string Reference, string Email, string FirstName, string LastName);

public sealed record Plan(
    int? Id,
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit);

/// <param name="Truncated">True when the provider had more plans than the page cap allowed reading.</param>
public sealed record PlanCatalog(IReadOnlyList<Plan> Plans, bool Truncated);

public sealed record BillingSubscription(
    int Id,
    string State,
    bool IsLive,
    string? PlanHandle,
    string? PlanName,
    long? PlanPriceInCents,
    long? BilledPriceInCents,
    string? Currency,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? CreatedAt);

/// <param name="Truncated">True when the provider had more subscriptions than the page cap allowed reading.</param>
public sealed record SubscriptionList(IReadOnlyList<BillingSubscription> Subscriptions, bool Truncated);

/// <param name="Changed">
/// True when this request changed something at the provider; false when the subscription was already in the
/// requested state (a repeated request), in which case nothing was sent.
/// </param>
public sealed record SubscriptionChange(BillingSubscription Subscription, bool Changed);
