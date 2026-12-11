using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Narrow port onto the billing provider. Every failure surfaces as <see cref="BillingProviderException"/>;
/// the caller's own cancellation surfaces as <see cref="System.OperationCanceledException"/>.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Walks the configured product family's products (bounded by a page cap).</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>Returns the Maxio customer id for <paramref name="reference"/>, or null when no customer has it.</summary>
    Task<int?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Creates a customer carrying <paramref name="user"/>'s reference. Sent at most once.</summary>
    Task<int> CreateCustomerAsync(BillingUser user, string firstName, string lastName, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the site's invoicing architecture and returns the collection method a subscription without a
    /// payment method must use there. Fails when the site does not say which architecture it has.
    /// </summary>
    Task<BillingCollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken);

    /// <summary>Creates a subscription. Sent at most once; an ambiguous failure is <see cref="BillingFailureKind.OutcomeUnknown"/>.</summary>
    Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string subscriptionReference,
        BillingCollectionMethod collectionMethod, CancellationToken cancellationToken);

    /// <summary>Looks a subscription up by the reference it was created with, or null when none has it.</summary>
    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string subscriptionReference, CancellationToken cancellationToken);

    /// <summary>All subscriptions belonging to a customer.</summary>
    Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}
