using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface IMaxioBillingService
{
    Task<SubscriptionPlanListResponse> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionSubscribeResult> SubscribeAsync(
        ApplicationUser user,
        string productHandle,
        CancellationToken cancellationToken);

    Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken);

    Task ReconcilePendingAsync(CancellationToken cancellationToken);
}

public sealed record SubscriptionSubscribeResult(SubscriptionSummary Subscription, bool IsPending);

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public List<SubscriptionPlan> Plans { get; set; } = [];

    public bool IsPartial { get; set; }
}

public sealed class SubscriptionPlan
{
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long? PriceInCents { get; set; }

    public decimal? Price { get; set; }

    public string? Currency { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }
}

public sealed class SubscriptionSummary
{
    public int? SubscriptionId { get; set; }

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public long? PriceInCents { get; set; }

    public decimal? Price { get; set; }

    public string? Currency { get; set; }

    public string? State { get; set; }

    public System.DateTimeOffset? NextBillingDate { get; set; }
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionSummary> Subscriptions { get; set; } = [];

    public bool IsPending { get; set; }
}

public sealed class SubscribeRequest : BaseRequest
{
    public string ProductHandle { get; set; } = string.Empty;
}
