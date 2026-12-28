using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The authenticated shopper, taken from the validated JWT (never from a request body).</summary>
public sealed record SubscriberIdentity(string UserName, string Email);

public sealed record PlanView(string Handle, string Name, string? Description, decimal Price, string Currency, int? Interval, string? IntervalUnit);

public sealed record SubscriptionView(
    int SubscriptionId,
    string? State,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt);

public sealed record Page<T>(IReadOnlyList<T> Items, bool IsTruncated);

/// <summary>Failure with a caller-safe message and the HTTP status the endpoint should answer.</summary>
public sealed class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public SubscriptionException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }
}

public interface ISubscriptionService
{
    Task<Page<PlanView>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionView> SubscribeAsync(SubscriberIdentity who, string planHandle, CancellationToken ct);
    Task<Page<SubscriptionView>> ListMineAsync(SubscriberIdentity who, CancellationToken ct);
    Task<SubscriptionView> SwitchAsync(SubscriberIdentity who, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionView> CancelAsync(SubscriberIdentity who, int subscriptionId, CancellationToken ct);
}
