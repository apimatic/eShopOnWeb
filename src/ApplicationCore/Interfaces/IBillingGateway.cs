using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing provider. Every failure surfaces as a <see cref="BillingException"/>; a create whose
/// result is not known surfaces as <see cref="BillingFailure.OutcomeUnknown"/>.
/// </summary>
public interface IBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <returns>Null when the provider has no customer with this reference.</returns>
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    /// <returns>Null when the provider has no subscription with this reference.</returns>
    Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    Task<PlanSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference,
        CancellationToken cancellationToken);
}
