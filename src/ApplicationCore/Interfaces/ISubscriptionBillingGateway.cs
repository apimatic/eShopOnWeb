using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Every failure surfaces as a
/// <see cref="Exceptions.BillingException"/>, except that a cancelled read throws
/// <see cref="System.OperationCanceledException"/>.
/// </summary>
public interface ISubscriptionBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>Returns the billing customer id for the reference, or null when there is none.</summary>
    Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken);

    Task<int> CreateCustomerAsync(BillingCustomerDetails customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken);
}
