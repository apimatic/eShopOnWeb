using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The store's view of the recurring-billing provider (the billing system of record). Every member throws
/// <see cref="Exceptions.BillingProviderException"/> — and nothing provider-specific — when the provider
/// cannot be reached, refuses the call, or answers with something unreadable. A caller's own cancellation
/// propagates as <see cref="System.OperationCanceledException"/>.
/// </summary>
public interface ISubscriptionBillingGateway
{
    /// <summary>Lists the (non-archived) plans of the configured product family.</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>Returns the customer with this reference, or null when the provider has none.</summary>
    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Creates a customer. Sent at most once: the provider call is never retried automatically.</summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    /// <summary>Returns the subscription with this reference, or null when the provider has none.</summary>
    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Creates a subscription. Sent at most once: the provider call is never retried automatically.</summary>
    Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken);

    /// <summary>Lists a customer's subscriptions, or returns null when the provider no longer knows the customer id.</summary>
    Task<IReadOnlyList<BillingSubscription>?> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}
