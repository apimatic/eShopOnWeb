using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionResult> SubscribeAsync(CustomerIdentity customer, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(CustomerIdentity customer, CancellationToken cancellationToken);
}

/// <summary>Raised when a requested plan handle is not part of the configured product family.</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string handle)
        : base($"No subscription plan with handle '{handle}' is available in the configured Maxio product family.")
    {
    }
}
