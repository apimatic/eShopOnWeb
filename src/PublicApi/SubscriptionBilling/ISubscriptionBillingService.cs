using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Recurring subscriptions, with Maxio Advanced Billing as the system of record.
/// All failures surface as <see cref="BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<PlanList> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="userName"/> and subscribes them to the plan.
    /// Repeating the call returns the existing live subscription instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}

/// <param name="IsTruncated">True when the catalog holds more plans than were read.</param>
public record PlanList(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsTruncated);

/// <param name="Created">False when an existing subscription was returned.</param>
public record SubscribeResult(SubscriptionDto Subscription, bool Created);
