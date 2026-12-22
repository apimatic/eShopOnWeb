using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// A subscribable plan, projected from a Maxio product that belongs to the configured
/// product family.
/// </summary>
public sealed class SubscriptionPlan
{
    public long Id { get; init; }

    public string Name { get; init; } = string.Empty;

    /// <summary>Stable API handle of the plan — the identifier used when subscribing.</summary>
    public string? Handle { get; init; }

    public string? Description { get; init; }

    /// <summary>Recurring price in the minor units of the site currency (Maxio reports cents).</summary>
    public long? PriceInCents { get; init; }

    /// <summary>Numeric billing interval (e.g. 1).</summary>
    public int? Interval { get; init; }

    /// <summary>Billing interval unit as defined by Maxio ("month" or "day").</summary>
    public string? IntervalUnit { get; init; }

    /// <summary>One-time setup fee, if any.</summary>
    public long? InitialChargeInCents { get; init; }

    /// <summary>Trial price, if the plan has a trial.</summary>
    public long? TrialPriceInCents { get; init; }

    public bool RequireCreditCard { get; init; }

    public bool Taxable { get; init; }
}

/// <summary>
/// A subscription held by the authenticated eShopOnWeb user, projected from a Maxio
/// subscription object.
/// </summary>
public sealed class SubscriptionInfo
{
    public long Id { get; init; }

    /// <summary>
    /// Maxio subscription state (active, trialing, past_due, canceled, ...), using the
    /// state vocabulary defined by the Maxio OpenAPI specification.
    /// </summary>
    public string State { get; init; } = string.Empty;

    public string? PlanName { get; init; }

    public string? PlanHandle { get; init; }

    /// <summary>Recurring price in minor units, as billed for this subscription.</summary>
    public long? PriceInCents { get; init; }

    public int? Interval { get; init; }

    public string? IntervalUnit { get; init; }

    /// <summary>
    /// The date/time of the next regularly scheduled charge attempt. Maxio exposes this as
    /// <c>current_period_ends_at</c> — "the end of the current (recurring) period (i.e., when
    /// the next regularly scheduled attempted charge will occur)".
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; init; }

    public DateTimeOffset? CurrentPeriodStart { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? ActivatedAt { get; init; }

    public string? Currency { get; init; }
}

/// <summary>
/// The eShopOnWeb subscriber (Maxio customer) a subscription belongs to.
/// </summary>
public sealed class Subscriber
{
    /// <summary>
    /// Unique account identifier of the eShopOnWeb user (the JWT name claim). Used as the
    /// Maxio customer <c>reference</c>, which the specification guarantees to be unique.
    /// </summary>
    public string Reference { get; init; } = string.Empty;

    public string? Email { get; init; }

    public string FirstName { get; init; } = string.Empty;

    public string LastName { get; init; } = string.Empty;
}

/// <summary>
/// Resolves an authenticated eShopOnWeb user into the information needed to create their
/// Maxio customer record.
/// </summary>
public interface ISubscriberResolver
{
    Task<Subscriber> ResolveAsync(string userReference, CancellationToken cancellationToken = default);
}

/// <summary>
/// Outcome of a subscribe operation: the subscription in Maxio plus whether this call
/// created it or returned an existing one (idempotent replays).
/// </summary>
public sealed class SubscriptionResult
{
    public SubscriptionResult(SubscriptionInfo subscription, Subscriber subscriber, long customerId, bool isNewSubscription)
    {
        Subscription = subscription;
        Subscriber = subscriber;
        CustomerId = customerId;
        IsNewSubscription = isNewSubscription;
    }

    public SubscriptionInfo Subscription { get; }

    public Subscriber Subscriber { get; }

    /// <summary>The Maxio customer id this subscription belongs to.</summary>
    public long CustomerId { get; }

    /// <summary>
    /// True when a new subscription was created; false when an existing subscription for
    /// the same plan was returned unchanged (the operation is idempotent).
    /// </summary>
    public bool IsNewSubscription { get; }
}

/// <summary>
/// Application service for subscription billing against Maxio Advanced Billing:
/// browsing plans, idempotently enrolling the authenticated user as a Maxio customer
/// and subscribing them to a plan, and listing the user's subscriptions.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the subscribable plans of the configured Maxio product family.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all Maxio subscriptions of the given eShopOnWeb user. Returns an empty
    /// list when the user has no Maxio customer (yet).
    /// </summary>
    Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user, subscribes them to the plan with the
    /// given product handle, and returns the resulting subscription. The operation is
    /// idempotent: when the user already holds a subscription to the same plan that has
    /// not reached an end-of-life state, that subscription is returned instead of creating
    /// a duplicate.
    /// </summary>
    Task<SubscriptionResult> SubscribeAsync(string userReference, string productHandle, CancellationToken cancellationToken = default);
}