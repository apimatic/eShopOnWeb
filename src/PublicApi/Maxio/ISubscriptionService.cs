using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionMutationResult> SubscribeAsync(
        string userKey,
        string? email,
        string planHandle,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        string userKey,
        CancellationToken cancellationToken);
}

public sealed class PlanNotFoundException : Exception
{
    public PlanNotFoundException(string handle)
        : base($"The subscription plan '{handle}' is not available in this catalog.")
    {
        Handle = handle;
    }

    public string Handle { get; }
}
