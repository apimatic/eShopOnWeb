using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the Maxio-backed billing service so endpoint tests
/// exercise routing, auth, and serialization without touching Maxio.
/// </summary>
internal sealed class FakeSubscriptionBillingService : ISubscriptionBillingService
{
    private const string PlanHandle = "eshop-pro";

    public List<SubscriptionPlanInfo> Plans { get; } = new()
    {
        new SubscriptionPlanInfo(
            Id: 7126957,
            Handle: PlanHandle,
            Name: "Pro Plan",
            Description: "Pro subscription",
            PriceInCents: 29900,
            Interval: 1,
            IntervalUnit: "month",
            TrialPriceInCents: null,
            TrialInterval: null,
            TrialIntervalUnit: null,
            InitialChargeInCents: null,
            Taxable: false,
            RequireCreditCard: false,
            FamilyHandle: "eshop-subscribe",
            FamilyName: "eShop Subscribe"),
        new SubscriptionPlanInfo(
            Id: 7126958,
            Handle: "basic-plan",
            Name: "Basic Plan",
            Description: "Basic subscription",
            PriceInCents: 2900,
            Interval: 1,
            IntervalUnit: "month",
            TrialPriceInCents: null,
            TrialInterval: null,
            TrialIntervalUnit: null,
            InitialChargeInCents: null,
            Taxable: false,
            RequireCreditCard: false,
            FamilyHandle: "eshop-subscribe",
            FamilyName: "eShop Subscribe")
    };

    public Dictionary<string, List<UserSubscriptionInfo>> SubscriptionsByUser { get; } = new();

    public List<string> SubscribeCalls { get; } = new();

    public Task<IReadOnlyList<SubscriptionPlanInfo>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<SubscriptionPlanInfo>>(Plans);
    }

    public Task<UserSubscriptionResult> SubscribeAsync(string userName, string productHandle, CancellationToken cancellationToken = default)
    {
        SubscribeCalls.Add($"{userName}|{productHandle}");

        if (!Plans.Any(plan => plan.Handle == productHandle))
        {
            throw new SubscriptionPlanNotFoundException(productHandle);
        }

        if (!SubscriptionsByUser.TryGetValue(userName, out var subscriptions))
        {
            subscriptions = new List<UserSubscriptionInfo>();
            SubscriptionsByUser[userName] = subscriptions;
        }

        var existing = subscriptions.FirstOrDefault(subscription =>
            subscription.PlanHandle == productHandle &&
            subscription.State is not ("canceled" or "expired" or "failed_to_create" or "trial_ended"));

        if (existing is not null)
        {
            return Task.FromResult(new UserSubscriptionResult(existing, WasCreated: false));
        }

        var plan = Plans.Single(candidate => candidate.Handle == productHandle);
        var created = new UserSubscriptionInfo(
            Id: 9100 + subscriptions.Count,
            State: "active",
            Reference: $"eshop-{userName}-{productHandle}",
            CustomerId: 555,
            PlanHandle: plan.Handle,
            PlanName: plan.Name,
            PriceInCents: plan.PriceInCents,
            Interval: plan.Interval,
            IntervalUnit: plan.IntervalUnit,
            NextBillingDate: new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero),
            CurrentPeriodStartedAt: new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero),
            CurrentPeriodEndedAt: new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero),
            CreatedAt: new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero),
            ActivatedAt: new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero),
            CanceledAt: null,
            TrialStartedAt: null,
            TrialEndedAt: null);

        subscriptions.Add(created);
        return Task.FromResult(new UserSubscriptionResult(created, WasCreated: true));
    }

    public Task<IReadOnlyList<UserSubscriptionInfo>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        SubscriptionsByUser.TryGetValue(userName, out var subscriptions);
        return Task.FromResult<IReadOnlyList<UserSubscriptionInfo>>(
            (subscriptions ?? new List<UserSubscriptionInfo>())
                .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
                .ToList());
    }
}