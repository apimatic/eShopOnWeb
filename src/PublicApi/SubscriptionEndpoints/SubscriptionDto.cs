using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }
    public string? Reference { get; set; }
    public int CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string ProductHandle => PlanHandle;
    public string PlanName { get; set; } = string.Empty;
    public string ProductName => PlanName;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string Currency { get; set; } = string.Empty;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? NextBillingDate => NextBillingAt;
    public DateTimeOffset? NextAssessmentAt => NextBillingAt;
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? PaymentCollectionMethod { get; set; }

    public static SubscriptionDto FromDomain(BillingSubscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Currency = subscription.Currency,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            State = subscription.State,
            NextBillingAt = subscription.NextBillingAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}
