using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Every failure surfaces as a
/// <see cref="Microsoft.eShopWeb.ApplicationCore.Exceptions.BillingException"/>; cancellation passes through.
/// </summary>
public interface IBillingGateway
{
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <returns>The customer, or null when the provider has no customer with that reference.</returns>
    Task<BillingCustomer?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlanSubscription>> GetSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    /// <returns>The subscription, or null when the provider has none with that reference.</returns>
    Task<PlanSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken);

    /// <summary>Sends the create at most once. It cannot be cancelled, because an abandoned create may still take effect.</summary>
    Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber);

    /// <inheritdoc cref="CreateCustomerAsync"/>
    Task<PlanSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string subscriptionReference);
}
