using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Every failure is reported as a
/// <see cref="Exceptions.BillingException"/>; only reads let a cancellation through.
/// </summary>
public interface IBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The customer's id, or null when the billing system has no customer with that reference.</returns>
    Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Sent at most once. A lost reply is <see cref="Exceptions.BillingFailure.OutcomeUnknown"/>.</summary>
    Task<int> CreateCustomerAsync(BillingCustomerProfile profile, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    /// <summary>Sent at most once. A lost reply is <see cref="Exceptions.BillingFailure.OutcomeUnknown"/>.</summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken);
}
