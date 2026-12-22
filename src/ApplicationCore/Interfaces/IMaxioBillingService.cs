using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Maxio;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by Maxio Advanced Billing.
/// Maxio is the billing system of record: customers are keyed by a stable
/// eShopOnWeb <c>reference</c> value and subscriptions live entirely in Maxio.
/// </summary>
public interface IMaxioBillingService
{
    /// <summary>
    /// Lists the subscribable plans (products) in the configured Maxio product family.
    /// </summary>
    Task<IReadOnlyList<MaxioPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the Maxio customer for the given eShopOnWeb user, creating it if it does not
    /// exist yet. Idempotent: concurrent or repeated calls never create more than one customer
    /// for a given reference.
    /// </summary>
    Task<MaxioCustomer> GetOrCreateCustomerAsync(MaxioCustomerInfo customerInfo, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrolls the customer in the plan identified by <paramref name="productHandle"/> and
    /// returns the resulting subscription. Idempotent: if the customer already has a live
    /// subscription to that plan, the existing subscription is returned instead of creating
    /// a duplicate (flagged via <see cref="MaxioSubscriptionEnrollment.AlreadyExisted"/>).
    /// </summary>
    Task<MaxioSubscriptionEnrollment> SubscribeAsync(MaxioCustomerInfo customerInfo, string productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns all subscriptions belonging to the Maxio customer for the given eShopOnWeb
    /// user. Returns an empty list when no Maxio customer exists yet for the user.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(MaxioCustomerInfo customerInfo, CancellationToken cancellationToken = default);
}