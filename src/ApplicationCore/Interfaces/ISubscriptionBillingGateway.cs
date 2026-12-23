using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The recurring-billing system of record. Every member raises
/// <see cref="Exceptions.BillingProviderException"/> on failure and nothing provider-specific.
/// "Not there" is a <c>null</c> return, never an exception, and never the result of a failed read.
/// </summary>
public interface ISubscriptionBillingGateway
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Sent at most once. A failure that is not a definite refusal leaves the outcome unknown.</summary>
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, long customerId, CancellationToken cancellationToken);

    /// <summary>Sent at most once. A failure that is not a definite refusal leaves the outcome unknown.</summary>
    Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken);
}
