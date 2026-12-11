using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record PlanInfo(string Handle, string Name, long? PriceInCents, int? Interval, string? IntervalUnit);

public record PlanList(IReadOnlyList<PlanInfo> Plans, bool Truncated);

public record SubscriptionInfo(
    long? Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate);

/// <summary>Billing failure translated to something safe to show callers.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionInfo> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionInfo>> ListMySubscriptionsAsync(string userName, CancellationToken ct);
}
