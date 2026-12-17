using System;
using Microsoft.eShopWeb.ApplicationCore.Subscription;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int? ProductId { get; set; }
    public int PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? CustomerId { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public SubscriptionPlanDto? Product { get; set; }

    public static SubscriptionDto FromDomain(SubscriptionInfo subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            ProductId = subscription.ProductId,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Currency = subscription.Currency,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            CustomerId = subscription.CustomerId,
            CreatedAt = subscription.CreatedAt,
            Product = subscription.Product is null ? null : SubscriptionPlanDto.FromDomain(subscription.Product)
        };
    }
}
