using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public int? CustomerId { get; set; }
    public int? PlanId { get; set; }
    public int? ProductId { get; set; }
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? PlanName { get; set; }
    public string? ProductName { get; set; }
    public SubscriptionPlanSummary? Plan { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? NextBillingDate => NextBillingAt;
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? TrialStartedAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public long? BalanceInCents { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? PaymentType { get; set; }
    public int? ProductPricePointId { get; set; }
}

