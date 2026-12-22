using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing against the Maxio Advanced Billing system of record.
/// Additive to the one-time Catalog → Basket → Order flow. Implementations live in
/// Infrastructure; no Maxio SDK type crosses this boundary.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>
    /// Lists the subscription plans (products) offered by the configured product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlanDto>> ListSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for <paramref name="username"/> (idempotently), then
    /// enrolls the customer in the plan identified by <paramref name="planHandle"/>. A second
    /// concurrent or repeated request for the same user + plan never creates a duplicate
    /// subscription; the existing live subscription is returned instead.
    /// </summary>
    Task<SubscriptionResult> SubscribeAsync(string username, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the subscriptions belonging to the Maxio customer for <paramref name="username"/>.
    /// A user with no Maxio customer yet gets an empty list.
    /// </summary>
    Task<IReadOnlyList<UserSubscriptionDto>> ListMySubscriptionsAsync(string username, CancellationToken cancellationToken = default);
}

/// <summary>
/// A subscription plan (a Maxio product within the configured product family).
/// </summary>
public sealed record SubscriptionPlanDto
{
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public int? Interval { get; init; }
    /// <summary>The raw wire value of the billing interval unit (e.g. "month", "day").</summary>
    public string? IntervalUnit { get; init; }
    public bool? Taxable { get; init; }
}

/// <summary>
/// A subscription as it belongs to a user, as reported back by the API.
/// </summary>
public sealed record UserSubscriptionDto
{
    public int? SubscriptionId { get; init; }
    public string? Reference { get; init; }
    public string? ProductHandle { get; init; }
    public string? ProductName { get; init; }
    public long? ProductPriceInCents { get; init; }
    /// <summary>The raw wire value of the subscription state (e.g. "active", "canceled").</summary>
    public string? State { get; init; }
    /// <summary>
    /// The next regularly scheduled attempted charge (Maxio <c>current_period_ends_at</c>);
    /// the billing system carries no separate next-billing-date field.
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public string? Currency { get; init; }
}

/// <summary>
/// The outcome of a subscribe request: the subscription (newly created, or an existing live
/// one returned for idempotency) and whether this request created it.
/// </summary>
public sealed record SubscriptionResult
{
    public required UserSubscriptionDto Subscription { get; init; }
    public bool Created { get; init; }
}