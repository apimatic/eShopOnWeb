using System;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int? ProductId { get; set; }
    public int? PricePointId { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public int? CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public long BalanceInCents { get; set; }
    public string? Currency { get; set; }

    public static SubscriptionDto From(SubscriptionDetails details)
    {
        return new SubscriptionDto
        {
            Id = details.Id,
            Reference = details.Reference,
            PlanHandle = details.PlanHandle,
            PlanName = details.PlanName,
            ProductId = details.ProductId,
            PricePointId = details.PricePointId,
            PriceInCents = details.PriceInCents,
            Price = details.Price,
            Interval = details.Interval,
            IntervalUnit = details.IntervalUnit,
            State = details.State,
            NextBillingDate = details.NextBillingDate,
            CurrentPeriodEndsAt = details.CurrentPeriodEndsAt,
            NextAssessmentAt = details.NextAssessmentAt,
            CurrentPeriodStartedAt = details.CurrentPeriodStartedAt,
            ActivatedAt = details.ActivatedAt,
            CreatedAt = details.CreatedAt,
            CustomerId = details.CustomerId,
            CustomerReference = details.CustomerReference,
            BalanceInCents = details.BalanceInCents,
            Currency = details.Currency
        };
    }
}
