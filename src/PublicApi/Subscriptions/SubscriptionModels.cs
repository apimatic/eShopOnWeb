using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscriberIdentity(string UserName, string Email);

public class PlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public record PlanList(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscriptionList(IReadOnlyList<SubscriptionDto> Subscriptions, bool IsComplete);

public enum SubscriptionFailure
{
    BadRequest,
    NotFound,
    Conflict,
    Rejected,        // Maxio refused the request (422)
    Unavailable,     // Maxio unreachable / our credentials or quota / cannot verify
    UnknownOutcome   // write may or may not have taken effect
}

public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public int HttpStatus => Failure switch
    {
        SubscriptionFailure.BadRequest => 400,
        SubscriptionFailure.NotFound => 404,
        SubscriptionFailure.Conflict => 409,
        SubscriptionFailure.Rejected => 422,
        SubscriptionFailure.Unavailable => 503,
        _ => 504
    };
}

public interface ISubscriptionService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity who, string planHandle, CancellationToken ct);
    Task<SubscriptionList> ListMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string userName, int subscriptionId, string newPlanHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
