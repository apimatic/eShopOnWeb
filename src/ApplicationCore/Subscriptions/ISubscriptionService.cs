using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The authenticated shopper, as the billing system needs to know them.</summary>
/// <param name="UserId">Stable eShopOnWeb user id (never the user name, which can change).</param>
public record SubscriptionUser(string UserId, string Email);

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit, string? Description);

public record SubscriptionInfo(
    int SubscriptionId,
    string State,
    bool IsActive,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

public enum SubscriptionFailureKind
{
    /// <summary>The caller asked for something invalid (e.g. a plan that is not offered).</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or is not the caller's.</summary>
    NotFound,
    /// <summary>The billing system refused the request.</summary>
    Rejected,
    /// <summary>The billing system could not be reached or misbehaved.</summary>
    Unavailable,
    /// <summary>The billing system did not answer in time.</summary>
    Timeout,
    /// <summary>A write may or may not have taken effect.</summary>
    OutcomeUnknown,
}

public class SubscriptionException : Exception
{
    public SubscriptionFailureKind Kind { get; }

    public SubscriptionException(SubscriptionFailureKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionInfo> SubscribeAsync(SubscriptionUser user, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionInfo>> ListMineAsync(SubscriptionUser user, CancellationToken ct);
    Task<SubscriptionInfo> SwitchPlanAsync(SubscriptionUser user, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionInfo> CancelAsync(SubscriptionUser user, int subscriptionId, CancellationToken ct);
}
