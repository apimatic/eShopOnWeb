using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription belonging to the authenticated user, as confirmed by Maxio.
/// </summary>
public class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public int? ProductId { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
    public int? PriceInCents { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto FromModel(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State,
        ProductId = subscription.Product?.Id ?? subscription.ProductId,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        Currency = subscription.Currency,
        // Maxio leaves next_billing_at unset for remittance-collected subscriptions; the
        // next assessment / period end is the effective next billing date in that case.
        NextBillingAt = subscription.NextBillingAt ?? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        CreatedAt = subscription.CreatedAt,
    };
}