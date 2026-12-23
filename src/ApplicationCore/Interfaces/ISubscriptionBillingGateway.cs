using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the subscription billing provider - the system of record for plans, customers and
/// subscriptions.
/// </summary>
/// <remarks>
/// Every member throws <see cref="BillingUnavailableException"/> when the provider cannot be reached
/// or answers unexpectedly, and <see cref="BillingRequestRejectedException"/> when it understood the
/// request and refused it.
/// </remarks>
public interface ISubscriptionBillingGateway
{
    /// <summary>Lists the plans currently on sale in the configured catalog.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds the customer created for <paramref name="reference"/>, or null when there is none.</summary>
    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a customer. The provider rejects a second customer with the same reference.
    /// </summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription the customer has ever had, in any state.</summary>
    Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>Finds the subscription created with <paramref name="reference"/>, or null when there is none.</summary>
    Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a subscription. The provider rejects a second subscription with the same reference.
    /// </summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default);
}
