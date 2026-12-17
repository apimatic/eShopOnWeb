using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

public class SubscriptionPlan
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public int? PricePointId { get; set; }
    public string? PricePointHandle { get; set; }
    public string? PricePointName { get; set; }
    public long? InitialChargeInCents { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public int? ExpirationInterval { get; set; }
    public string? ExpirationIntervalUnit { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }
}

public class UserSubscription
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string State { get; set; } = string.Empty;
    public SubscriptionPlan? Plan { get; set; }
    public int? ProductId { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; set; }
    public int? ProductPricePointId { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public int? CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public string? CustomerEmail { get; set; }
    public string? PaymentCollectionMethod { get; set; }
}

public class SubscribeResult
{
    public SubscribeResult(UserSubscription subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public UserSubscription Subscription { get; }
    public bool Created { get; }
}
