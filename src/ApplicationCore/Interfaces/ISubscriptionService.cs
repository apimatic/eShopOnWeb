using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}

public sealed class SubscribeResult
{
    public SubscribeResult(UserSubscription subscription, bool created)
    {
        Subscription = subscription ?? throw new ArgumentNullException(nameof(subscription));
        Created = created;
    }

    public UserSubscription Subscription { get; }
    public bool Created { get; }
}
