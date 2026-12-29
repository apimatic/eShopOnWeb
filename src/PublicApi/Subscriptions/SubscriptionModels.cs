using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscriberIdentity(string Reference, string Email, string FirstName, string LastName);

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

/// <summary>Plans offered, with a flag saying whether the plan list is complete.</summary>
public record PlanListResult(IReadOnlyList<SubscriptionPlanDto> Plans, bool IsComplete);

public enum SubscriptionFailure
{
    Invalid,          // 400
    NotFound,         // 404
    Conflict,         // 409
    PlanNotOffered,   // 422
    Unavailable       // provider failure / unknown outcome -> 5xx
}

/// <summary>Caller-safe failure of a subscription operation. Never carries SDK type names.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public HttpStatusCode? ProviderStatus { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, HttpStatusCode? providerStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        ProviderStatus = providerStatus;
    }

    public int HttpStatus => Failure switch
    {
        SubscriptionFailure.Invalid => 400,
        SubscriptionFailure.NotFound => 404,
        SubscriptionFailure.Conflict => 409,
        SubscriptionFailure.PlanNotOffered => 422,
        _ => ProviderStatus is HttpStatusCode.TooManyRequests ? 503 : 502
    };
}

public interface ISubscriptionService
{
    Task<PlanListResult> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListSubscriptionsAsync(SubscriberIdentity who, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(SubscriberIdentity who, string planHandle);
    Task<SubscriptionDto> SwitchAsync(SubscriberIdentity who, int subscriptionId, string newPlanHandle);
    Task<SubscriptionDto> CancelAsync(SubscriberIdentity who, int subscriptionId);
}
