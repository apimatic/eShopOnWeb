using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing provider. Every provider failure surfaces as a <see cref="BillingException"/>. A create that
/// may have been applied despite failing uses <see cref="BillingErrorKind.OutcomeUnknown"/>; any other kind
/// means it definitely was not.
/// </summary>
public interface IBillingGateway
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>Null only when the provider states that no such customer exists.</returns>
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Takes no cancellation token: abandoning a write midway leaves its outcome unknown.</summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    /// <returns>Null only when the provider states that no such subscription exists.</returns>
    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Takes no cancellation token: abandoning a write midway leaves its outcome unknown.</summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference);
}
