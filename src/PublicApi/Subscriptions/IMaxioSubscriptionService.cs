using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioSubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct = default);

    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, long? planId,
        CancellationToken ct = default);

    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken ct = default);
}

/// <summary>The requested plan is not an active plan in the configured product family.</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string plan)
        : base($"Subscription plan '{plan}' was not found in the configured Maxio product family.")
    {
    }
}
