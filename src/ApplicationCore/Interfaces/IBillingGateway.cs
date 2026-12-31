using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing provider. Every failure surfaces as a <see cref="Exceptions.BillingException"/>;
/// a lookup returns null only when the provider definitely has no such record.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Identifies the provider site this gateway talks to.</summary>
    string Scope { get; }

    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Sent at most once. Not cancellable: once sent, abandoning it would only lose the result.</summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, string customerReference, CancellationToken cancellationToken);

    /// <summary>Sent at most once. Not cancellable: once sent, abandoning it would only lose the result.</summary>
    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string reference);
}
