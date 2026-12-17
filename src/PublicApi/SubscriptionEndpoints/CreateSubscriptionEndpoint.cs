using System;
using System.Security.Claims;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
    public int? PlanId { get; set; }
    public int? ProductId { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? SnakePlanHandle { get; set; }

    [JsonPropertyName("product_handle")]
    public string? SnakeProductHandle { get; set; }

    public string? ResolvePlanHandle()
    {
        return FirstNonEmpty(PlanHandle, ProductHandle, Handle, Plan, SnakePlanHandle, SnakeProductHandle);
    }

    public int? ResolvePlanId()
    {
        return PlanId ?? ProductId;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
    public bool Created { get; set; }

    public int Id => Subscription.Id;
    public string? Reference => Subscription.Reference;
    public string? State => Subscription.State;
    public int? CustomerId => Subscription.CustomerId;
    public int? PlanId => Subscription.PlanId;
    public int? ProductId => Subscription.ProductId;
    public string? PlanHandle => Subscription.PlanHandle;
    public string? ProductHandle => Subscription.ProductHandle;
    public string? PlanName => Subscription.PlanName;
    public string? ProductName => Subscription.ProductName;
    public SubscriptionPlanSummary? Plan => Subscription.Plan;
    public long? PriceInCents => Subscription.PriceInCents;
    public decimal? Price => Subscription.Price;
    public int? Interval => Subscription.Interval;
    public string? IntervalUnit => Subscription.IntervalUnit;
    public DateTimeOffset? NextBillingAt => Subscription.NextBillingAt;
    public DateTimeOffset? NextBillingDate => Subscription.NextBillingAt;
    public DateTimeOffset? NextAssessmentAt => Subscription.NextAssessmentAt;
    public DateTimeOffset? CurrentPeriodEndsAt => Subscription.CurrentPeriodEndsAt;
}
