using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the recurring-billing system of record. Implementations translate every provider failure into
/// <see cref="Exceptions.BillingRejectedException"/>, <see cref="Exceptions.BillingUnavailableException"/> or
/// <see cref="Exceptions.BillingOutcomeUnknownException"/>; no provider SDK type crosses this boundary.
/// </summary>
public interface ISubscriptionBillingGateway
{
    /// <summary>The non-archived plans of the configured product family.</summary>
    Task<BillingPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>The customer with this reference, or <c>null</c> when the provider has none.</summary>
    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the customer. If the outcome of the create is ambiguous, the implementation settles it by
    /// re-reading the customer by <see cref="NewBillingCustomer.Reference"/> before returning or throwing.
    /// </summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    /// <summary>The subscription with this reference, or <c>null</c> when the provider has none.</summary>
    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the subscription. If the outcome is ambiguous, the implementation re-reads it by
    /// <paramref name="reference"/>; when that cannot prove the outcome it throws
    /// <see cref="Exceptions.BillingOutcomeUnknownException"/>.
    /// </summary>
    Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId,
        CancellationToken cancellationToken);
}
