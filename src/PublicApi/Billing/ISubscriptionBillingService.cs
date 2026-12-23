using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriptionBillingService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted);

    /// <summary>Subscribes the user to a plan, or returns the live subscription they already have to it.</summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string? productHandle, CancellationToken requestAborted);

    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken requestAborted);
}

/// <param name="Created">False when the user already had this subscription.</param>
public record SubscribeResult(SubscriptionDto Subscription, bool Created);
