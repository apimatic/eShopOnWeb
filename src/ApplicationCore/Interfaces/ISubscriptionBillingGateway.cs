using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record for subscriptions. Implementations translate every provider failure into a
/// <see cref="Exceptions.BillingException"/>; the caller's own cancellation propagates unchanged.
/// </summary>
public interface ISubscriptionBillingGateway
{
    /// <summary>The product family whose products are offered as plans.</summary>
    string ProductFamilyHandle { get; }

    Task<PlanCatalog> GetPlanCatalogAsync(CancellationToken cancellationToken);

    /// <summary>Returns the customer with this reference, or null when the billing system has none.</summary>
    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a customer. When the outcome of the write cannot be confirmed (lost connection, timeout, provider
    /// error after the request may have been processed) it re-reads by <see cref="NewBillingCustomer.Reference"/>
    /// before returning, and throws <see cref="Exceptions.BillingOutcomeUnknownException"/> only when even that
    /// re-read cannot settle it.
    /// </summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the subscription with this reference when it belongs to <paramref name="billingCustomerId"/>,
    /// or null when there is none.
    /// </summary>
    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, int billingCustomerId, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a subscription. Unconfirmed outcomes are settled by re-reading by <paramref name="reference"/>
    /// before returning (see <see cref="CreateCustomerAsync"/>).
    /// </summary>
    Task<BillingSubscription> CreateSubscriptionAsync(int billingCustomerId, string planHandle, string reference, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int billingCustomerId, CancellationToken cancellationToken);
}

/// <summary>Data for a new billing customer.</summary>
public sealed record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);
