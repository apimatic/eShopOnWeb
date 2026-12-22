using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Orchestrates the eShopOnWeb ↔ Maxio subscription flow:
/// idempotent customer provisioning and plan enrollment.
/// </summary>
public interface ISubscriptionService
{
    /// <summary>Lists the plans (Maxio products) available in the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given eShopOnWeb user and enrolls
    /// them in the requested plan. Idempotent: a user who already has a live
    /// subscription to the plan is returned as-is instead of being enrolled twice.
    /// </summary>
    /// <param name="userId">The eShopOnWeb identity user id, used as the Maxio customer reference.</param>
    /// <param name="userEmail">The user's email address (Maxio requires it on the customer).</param>
    /// <param name="planHandle">Handle of the plan to subscribe to.</param>
    Task<SubscriptionDto> SubscribeAsync(string userId, string userEmail, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription belonging to the given eShopOnWeb user.</summary>
    Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}

/// <summary>Thrown when the requested plan does not exist in the configured Maxio product family.</summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}