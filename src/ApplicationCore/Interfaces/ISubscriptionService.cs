using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public sealed record SubscriberIdentity(string UserName, string Email);

public sealed record PlanDto(string Handle, string Name, string? Description, long PriceInCents, int? Interval, string? IntervalUnit);

public sealed record PlanListResult(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public sealed record SubscriptionDto(
    string? SubscriptionId,
    string PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CreatedAt);

public enum SubscriptionFailure
{
    InvalidRequest,
    PlanNotOffered,
    Rejected,
    Unavailable,
    Timeout,
    Upstream
}

public sealed class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public IReadOnlyList<string> Errors { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        Errors = errors ?? Array.Empty<string>();
    }
}

/// <summary>Recurring-subscription billing; the billing provider is the system of record.</summary>
public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity subscriber, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(string userName, CancellationToken ct);
}
