using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A subscribable plan (Maxio product) inside the configured product family.</summary>
public record MaxioPlan(
    long Id,
    string Handle,
    string Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    bool Taxable);

/// <summary>Input for a subscribe operation.</summary>
public record SubscribeRequest(string Username, string Email, string PlanHandle);

/// <summary>Outcome of a subscribe operation.</summary>
/// <param name="Subscription">The resulting Maxio subscription.</param>
/// <param name="WasNewlyCreated">False when an equivalent subscription already existed (idempotent re-subscribe).</param>
public record SubscribeOutcome(MaxioSubscription Subscription, bool WasNewlyCreated);

/// <summary>
/// Subscription billing capabilities backed by Maxio Advanced Billing as the
/// billing system of record.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the available subscription plans from the configured product family.</summary>
    Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user (idempotent — customers are matched
    /// by reference = username) and subscribes them to the requested plan. Subscribing
    /// twice to the same plan returns the existing subscription instead of creating a
    /// duplicate.
    /// </summary>
    /// <exception cref="MaxioPlanNotFoundException">The plan handle does not exist in the configured family.</exception>
    Task<SubscribeOutcome> SubscribeAsync(SubscribeRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the subscriptions belonging to the user's Maxio customer. Returns an empty
    /// list when the user has never subscribed (no Maxio customer exists yet).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string username, CancellationToken cancellationToken = default);
}

/// <summary>Thrown when the requested plan handle is not present in the configured Maxio product family.</summary>
public class MaxioPlanNotFoundException : Exception
{
    public MaxioPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}