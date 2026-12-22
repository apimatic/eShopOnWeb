using System;
using Microsoft.eShopWeb.ApplicationCore.Services;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A confirmed subscription of the authenticated user, as reported back by Subscribe and My-subscriptions.
/// </summary>
public class UserSubscriptionDto
{
    public int? MaxioSubscriptionId { get; set; }
    public string? Reference { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }

    /// <summary>The provider's subscription-state wire value (e.g. "active", "pending").</summary>
    public string? State { get; set; }

    /// <summary>When the next regularly scheduled attempted charge will occur (the provider's current-period end).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    /// <summary>Diverges from NextBillingAt when a renewal payment fails and is being retried.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public static UserSubscriptionDto FromInfo(UserSubscriptionInfo info) => new()
    {
        MaxioSubscriptionId = info.MaxioSubscriptionId,
        Reference = info.Reference,
        PlanHandle = info.PlanHandle,
        PlanName = info.PlanName,
        PriceInCents = info.PriceInCents,
        State = info.State,
        NextBillingAt = info.NextBillingAt,
        NextAssessmentAt = info.NextAssessmentAt,
        CreatedAt = info.CreatedAt
    };
}