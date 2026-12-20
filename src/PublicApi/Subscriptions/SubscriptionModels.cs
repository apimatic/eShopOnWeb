using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public enum SubscriptionFailureKind
{
    InvalidRequest,
    Conflict,
    Unavailable,
    Unknown
}

/// <summary>The only failure type that crosses the Maxio boundary into our endpoints.</summary>
public sealed class SubscriptionGatewayException : Exception
{
    public SubscriptionGatewayException(
        string message,
        SubscriptionFailureKind kind,
        int? providerStatusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
    }

    public SubscriptionFailureKind Kind { get; }
    public int? ProviderStatusCode { get; }
}

public sealed record SubscriptionPlan(
    string Handle,
    string Name,
    decimal Price,
    int? Interval,
    string? IntervalUnit,
    string? PricePointHandle,
    int? PricePointId);

public sealed record SubscriptionPlanList(
    IReadOnlyList<SubscriptionPlan> Plans,
    bool Truncated);

public sealed record SubscriptionDetails(
    int Id,
    string Reference,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingAt,
    int? PricePointId);

public interface ISubscriptionService
{
    Task<SubscriptionPlanList> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionDetails> SubscribeAsync(string userKey, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(string userKey, CancellationToken cancellationToken);
}
