using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.MaxioBilling;
using Microsoft.eShopWeb.MaxioBilling.Models;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for <see cref="ISubscriptionManager"/> so the subscription
/// endpoints can be exercised without calling the Maxio API.
/// </summary>
public class FakeSubscriptionManager : ISubscriptionManager
{
    public List<SubscriptionPlanInfo> Plans { get; } = new();

    public List<SubscriptionInfo> Subscriptions { get; } = new();

    public List<SubscribeOutcome> Outcomes { get; } = new();

    public List<(string UserId, string Email, string PlanHandle)> SubscribeCalls { get; } = new();

    public Func<string, SubscribeOutcome>? OutcomeFactory { get; set; }

    public Exception? SubscribeException { get; set; }

    public Task<IReadOnlyList<SubscriptionPlanInfo>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionPlanInfo>>(Plans);

    public Task<SubscribeOutcome> SubscribeAsync(SubscriptionUserInfo user, string planHandle, CancellationToken cancellationToken = default)
    {
        SubscribeCalls.Add((user.UserId, user.Email, planHandle));

        if (SubscribeException is not null)
        {
            throw SubscribeException;
        }

        if (OutcomeFactory is not null)
        {
            return Task.FromResult(OutcomeFactory(planHandle));
        }

        var outcome = Outcomes.Count > 0 ? Outcomes[0] : DefaultOutcome(planHandle);
        return Task.FromResult(outcome);
    }

    public Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(SubscriptionUserInfo user, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SubscriptionInfo>>(Subscriptions);

    private static SubscribeOutcome DefaultOutcome(string planHandle) =>
        new(
            new SubscriptionInfo(
                9001,
                "active",
                planHandle,
                planHandle,
                29900,
                1,
                "month",
                "USD",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddDays(30),
                DateTimeOffset.UtcNow.AddDays(30),
                DateTimeOffset.UtcNow,
                false),
            424242,
            true);
}