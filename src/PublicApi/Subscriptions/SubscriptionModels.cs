using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record PlanDto(string Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

public class ListSubscriptionPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False when the plan list was cut short by a cap.</summary>
    public bool IsComplete { get; set; } = true;
}

public class ListSubscriptionsResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public bool IsComplete { get; set; } = true;
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>A failure to carry out a subscription operation, with the HTTP status to present.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public int? RetryAfterSeconds { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null, int? retryAfterSeconds = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RetryAfterSeconds = retryAfterSeconds;
    }
}

public interface ISubscriptionService
{
    Task<ListSubscriptionPlansResponse> ListPlansAsync(System.Threading.CancellationToken ct);
    Task<ListSubscriptionsResponse> ListMySubscriptionsAsync(string username, System.Threading.CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string username, string? planHandle, System.Threading.CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string username, int subscriptionId, string? planHandle, System.Threading.CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string username, int subscriptionId, System.Threading.CancellationToken ct);
}
