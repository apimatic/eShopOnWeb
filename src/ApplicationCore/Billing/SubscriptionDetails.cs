using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionDetails
{
    public int? Id { get; init; }
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long? PriceInCents { get; init; }
    public decimal? Price => PriceInCents is null ? null : PriceInCents.Value / 100m;
    public string? State { get; init; }
    public DateTimeOffset? NextBillingAt { get; init; }
}
