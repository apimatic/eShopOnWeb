using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.SubscriptionBilling;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription capability backed by an external billing system of record.
/// Implemented by the Maxio Advanced Billing client in Infrastructure.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the active plans in the configured billing catalog.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a customer exists for the owner and enrolls them in the plan.
    /// Safe to call more than once for the same owner and plan.
    /// </summary>
    Task<SubscriptionDetails> SubscribeAsync(SubscribeRequest request, CancellationToken cancellationToken = default);

    /// <summary>Lists all subscriptions belonging to the owner.</summary>
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(SubscriptionOwner owner, CancellationToken cancellationToken = default);
}
