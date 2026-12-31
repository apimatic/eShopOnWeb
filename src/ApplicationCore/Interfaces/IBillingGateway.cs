using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The operations needed from the billing system of record. All methods throw
/// <see cref="BillingUnavailableException"/> when it cannot be used.
/// </summary>
/// <remarks>
/// References are identifiers assigned by this application. The billing system guarantees they are unique,
/// including between concurrent requests, which is what makes the create operations safe to repeat: they throw
/// <see cref="BillingReferenceConflictException"/> if the reference is taken and
/// <see cref="BillingOutcomeUnknownException"/> if it is unclear whether the record was created.
/// </remarks>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>The customer's id in the billing system, or null if there is no such customer.</returns>
    Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    /// <returns>The new customer's id in the billing system.</returns>
    Task<long> CreateCustomerAsync(string reference, Subscriber subscriber, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    Task<CustomerSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle, CancellationToken cancellationToken);
}
