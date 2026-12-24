using System;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string PlanHandle { get; set; }
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }
    public string State { get; set; }
    public DateTimeOffset? NextBillingDateUtc { get; set; }
    public DateTimeOffset? NextAssessmentAtUtc { get; set; }
    public DateTimeOffset? ActivatedAtUtc { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }

    public static SubscriptionDto FromModel(SubscriptionView subscription) => new()
    {
        Id = subscription.SubscriptionId,
        Reference = subscription.Reference,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents / 100m,
        Currency = subscription.Currency,
        State = subscription.State,
        NextBillingDateUtc = subscription.NextBillingDateUtc,
        NextAssessmentAtUtc = subscription.NextAssessmentAtUtc,
        ActivatedAtUtc = subscription.ActivatedAtUtc,
        ExpiresAtUtc = subscription.ExpiresAtUtc
    };
}