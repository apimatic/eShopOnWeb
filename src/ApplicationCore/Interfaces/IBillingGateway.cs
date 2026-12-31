using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the billing system of record. All members may throw
/// <see cref="Exceptions.BillingUnavailableException"/>. Creates may additionally throw
/// <see cref="Exceptions.BillingRejectedException"/> (including when the reference is taken),
/// <see cref="Exceptions.BillingConflictException"/> and <see cref="Exceptions.BillingOutcomeUnknownException"/>.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>Returns the customer's id in the billing system, or null when the reference is unknown.</summary>
    Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken);

    Task<long> CreateCustomerAsync(Subscriber subscriber, string customerReference, CancellationToken cancellationToken);

    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken);

    Task<Subscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken);

    Task<Subscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken);
}
