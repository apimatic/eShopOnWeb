using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the billing system of record. Implementations translate provider failures into
/// <see cref="Exceptions.BillingException"/>s.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Lists the plans shoppers may subscribe to.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the customer stored under <paramref name="reference"/>, or null when there is none.</summary>
    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.BillingValidationException">The customer was rejected, e.g. because the reference is already taken.</exception>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription of the customer, whatever its state.</summary>
    Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>Returns the subscription stored under <paramref name="reference"/>, or null when there is none.</summary>
    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <exception cref="Exceptions.BillingValidationException">The subscription was rejected, e.g. because the reference is already taken.</exception>
    Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken = default);
}
