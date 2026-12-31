using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Operations required from the external billing system. References are identifiers chosen by this application;
/// the billing system guarantees each is used at most once.
/// </summary>
/// <remarks>
/// Implementations throw <see cref="Exceptions.BillingRequestRejectedException"/> and
/// <see cref="Exceptions.BillingUnavailableException"/>. Writes take no cancellation token on purpose: abandoning
/// one midway would leave its outcome unknown.
/// </remarks>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    Task<BillingCustomer> CreateCustomerAsync(string reference, Subscriber subscriber);

    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    Task<PlanSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle);
}
