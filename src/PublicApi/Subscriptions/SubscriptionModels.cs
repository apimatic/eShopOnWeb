using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record PlanView(string Handle, string Name, long? PriceInCents, decimal? Price, string BillingInterval, string? Description);

public sealed record PlanListResult(IReadOnlyList<PlanView> Plans, bool IsTruncated);

public sealed record SubscriptionView(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string BillingInterval,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

public sealed record SubscriptionListResult(IReadOnlyList<SubscriptionView> Subscriptions, bool IsTruncated);

/// <summary>A failure already translated to what the caller should see. Messages are caller-safe.</summary>
public sealed class SubscriptionException : Exception
{
    public HttpStatusCode Status { get; }
    public bool Retryable { get; }

    public SubscriptionException(HttpStatusCode status, string message, bool retryable = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Retryable = retryable;
    }
}

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionView> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken ct);
    Task<SubscriptionListResult> ListMineAsync(Shopper shopper, CancellationToken ct);
    Task<SubscriptionView> SwitchAsync(Shopper shopper, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionView> CancelAsync(Shopper shopper, int subscriptionId, CancellationToken ct);
}
