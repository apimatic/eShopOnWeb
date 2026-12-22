using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription as held by Maxio Advanced Billing. <see cref="CurrentPeriodEndsAt"/> is the
/// next-billing date (the provider's subscription model has no separate next-billing field).
/// </summary>
public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public long? ProductPriceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
}