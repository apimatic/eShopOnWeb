using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the subscription billing system of record. Failures surface as
/// <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface ISubscriptionBillingGateway
{
    /// <summary>Lists the active plans of the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds the customer carrying the given reference, or null when there is none.</summary>
    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>Creates a customer. The billing system guarantees <see cref="NewBillingCustomer.Reference"/> is unique.</summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);

    /// <summary>Lists the customer's subscriptions (any state) to plans of the configured product family.</summary>
    Task<IReadOnlyList<PlanSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the customer to the plan. <paramref name="uniquenessToken"/> lets the billing system refuse a
    /// repeated submission of the same request (<see cref="Exceptions.BillingErrorKind.DuplicateSubmission"/>).
    /// </summary>
    Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string uniquenessToken,
        CancellationToken cancellationToken = default);
}
