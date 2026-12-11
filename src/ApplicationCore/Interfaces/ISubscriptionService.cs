using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit, bool Subscribable);

public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public record SubscriptionView(
    string PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate,
    int? MaxioSubscriptionId,
    bool Available = true);

public enum SubscribeOutcome { Created, Existing, Pending }

public record SubscribeResult(SubscribeOutcome Outcome, SubscriptionView? Subscription, string? Message);

public enum SubscriptionFailure { InvalidPlan, PlanNotSubscribable, Conflict, ProviderRejected, Unavailable }

public class SubscriptionServiceException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionServiceException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }
}

public interface ISubscriptionService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct);

    Task<SubscribeResult> SubscribeAsync(string userId, string email, string userName, string planHandle, CancellationToken ct);

    Task<IReadOnlyList<SubscriptionView>> ListMySubscriptionsAsync(string userId, CancellationToken ct);
}
