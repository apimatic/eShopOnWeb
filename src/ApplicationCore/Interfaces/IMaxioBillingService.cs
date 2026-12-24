using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription billing operations backed by Maxio Advanced Billing.
/// Maxio is the system of record for customers, plans and subscriptions.
/// </summary>
public interface IMaxioBillingService
{
    /// <summary>
    /// Lists the subscribable plans in the configured product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given eShopOnWeb identity and
    /// subscribes them to the requested plan. Repeated calls for the same
    /// customer and plan return the existing subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string? planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all Maxio subscriptions owned by the given eShopOnWeb identity.
    /// Returns an empty list when no Maxio customer exists yet.
    /// </summary>
    Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken = default);
}