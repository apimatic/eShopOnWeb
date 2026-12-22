using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Application-facing subscription billing operations backed by Maxio Advanced Billing
/// (the billing system of record). Idempotent by design: the Maxio customer is keyed on the
/// eShopOnWeb user id via the customer "reference", and subscribing reuses an existing
/// ongoing subscription to the same plan instead of creating a duplicate.
/// </summary>
public interface IMaxioBillingService
{
    /// <summary>
    /// Lists the subscribable plans (products) in the configured Product Family,
    /// excluding archived products.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the subscriber and enrolls them in the plan
    /// identified by handle or id. Returns the existing ongoing subscription for the plan
    /// instead of creating a duplicate when one is already in place.
    /// Returns null when no plan in the configured family matches.
    /// </summary>
    Task<MaxioSubscribeResult?> SubscribeAsync(MaxioSubscriber subscriber, string? planHandle, long? planId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to the subscriber's Maxio customer.
    /// Empty when the customer does not exist yet (never subscribed).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(MaxioSubscriber subscriber, CancellationToken cancellationToken = default);
}