using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionEnrollment> SubscribeAsync(
        SubscriptionCustomer customer,
        string planHandle,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken);
}

public sealed record SubscriptionCustomer(string UserId, string Email, string FirstName, string LastName);

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit);

public sealed record BillingSubscription(
    long Id,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset CreatedAt);

public sealed record SubscriptionEnrollment(BillingSubscription Subscription, bool Created);
