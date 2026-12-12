using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: plans, customers and subscriptions
/// live there, and every answer is read back from it.
/// </summary>
/// <remarks>Failures surface as <see cref="Exceptions.SubscriptionBillingException"/>.</remarks>
public interface ISubscriptionBillingService
{
    /// <summary>The plans currently on offer.</summary>
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrolls <paramref name="subscriber"/> in the plan named by <paramref name="planHandle"/>, creating their billing
    /// customer first if needed. Idempotent per user and plan: a repeated or concurrent call returns the same
    /// subscription instead of creating another.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for reads only. Once a write may have reached the provider it is
    /// carried through on the service's own time budget, so an abandoned request never leaves an unknown outcome.</param>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>The subscriptions held by the user named <paramref name="userName"/>; empty when they have none.</summary>
    Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
