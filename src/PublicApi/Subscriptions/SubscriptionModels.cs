using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A subscribeable plan discovered from the configured Maxio product family.</summary>
public sealed record SubscriptionPlanDto(
    string Handle,
    string Name,
    string Description,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit);

/// <summary>The authoritative state of a subscription as reported by Maxio.</summary>
public sealed record SubscriptionDto(
    long Id,
    long CustomerId,
    string State,
    string PlanHandle,
    string PlanName,
    long PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt,
    string Reference);

public sealed record SubscribeResult(SubscriptionDto Subscription, bool Created);

/// <summary>The eShopOnWeb identity behind the current bearer token.</summary>
public sealed record SubscriptionUserContext(string Id, string Email, string DisplayName);

public interface ISubscriptionUserAccessor
{
    Task<SubscriptionUserContext> GetCurrentUserAsync(CancellationToken cancellationToken = default);
}
