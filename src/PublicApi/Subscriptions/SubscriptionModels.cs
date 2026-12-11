using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string Name, decimal Price, int? Interval, string? IntervalUnit, bool RequiresPaymentMethod);

/// <summary>IsComplete is false when the plan list was cut short by the page cap.</summary>
public record PlanListResult(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscriptionDto(
    string PlanHandle,
    string? PlanName,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    int? MaxioSubscriptionId);

public record SubscribeResult(SubscriptionDto Subscription, bool AlreadySubscribed);

public enum SubscriptionFailureKind
{
    /// <summary>The request cannot be satisfied (unknown plan, Maxio refused it): 422.</summary>
    Rejected,
    /// <summary>Another request for the same user/plan is in flight or unresolved: 409.</summary>
    Conflict,
    /// <summary>Maxio could not be reached / answered unusably: 502.</summary>
    Unavailable,
}

public class SubscriptionException : Exception
{
    public SubscriptionFailureKind Kind { get; }
    public SubscriptionException(SubscriptionFailureKind kind, string message, Exception? inner = null) : base(message, inner) => Kind = kind;
}

public interface ISubscriptionService
{
    Task<PlanListResult> GetPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(string username, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string username, CancellationToken ct);
}
