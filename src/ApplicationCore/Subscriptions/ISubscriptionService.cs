using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record SubscriberIdentity(string UserKey, string Email, string FirstName, string LastName);

public record PlanInfo(string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit);

/// <summary>Plans offered; <see cref="IsComplete"/> is false when the listing was cut short by the page cap.</summary>
public record PlanListResult(IReadOnlyList<PlanInfo> Plans, bool IsComplete);

public record SubscriptionInfo(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    int? MaxioCustomerId);

public record SubscribeResult(SubscriptionInfo Subscription, bool AlreadySubscribed);

public enum SubscriptionFailure
{
    InvalidPlan,
    CatalogUnavailable,
    Conflict,
    ProviderRejected,
    ProviderUnavailable,
    OutcomeUnknown
}

public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }
}

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(SubscriberIdentity user, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(string userKey, CancellationToken ct);
}
