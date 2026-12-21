using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by an external billing system
/// (Maxio Advanced Billing). Implementations live in Infrastructure.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the subscription plans (products) available in the configured
    /// product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="username"/> and
    /// enrolls them in the given plan. Idempotent: if the user already has a
    /// live subscription to the plan, the existing subscription is returned
    /// instead of creating a duplicate. When <paramref name="productHandle"/>
    /// is null the first available plan in the family is used.
    /// </summary>
    Task<SubscriptionResult> SubscribeAsync(string username, string? productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions held by the billing customer for
    /// <paramref name="username"/>. Does not create a customer if none exists;
    /// an empty list is returned instead.
    /// </summary>
    Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(string username, CancellationToken cancellationToken = default);
}