using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>A purchasable recurring plan discovered from Maxio's product catalog.</summary>
public sealed record SubscriptionPlan(
    int ProductId,
    string Handle,
    string Name,
    string? Description,
    int PricePointId,
    long PriceInCents,
    string BillingInterval,
    bool RequiresPaymentMethod);

/// <summary>Shopper-facing view of a Maxio subscription.</summary>
public sealed record SubscriptionView(
    long Id,
    int CustomerId,
    string State,
    int ProductId,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    string BillingInterval,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CreatedAt,
    string? Reference);

/// <summary>Result of a subscribe request; <see cref="Created"/> is false when an
/// existing enrollment was returned (idempotent retry).</summary>
public sealed record SubscribeResult(SubscriptionView Subscription, bool Created);

/// <summary>Application-facing subscription operations. Maxio remains the system
/// of record: customer and subscription identity are derived deterministically
/// from the eShopOnWeb user id and looked up in Maxio before any write.</summary>
public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(string userId, string email, string? planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionView>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}
