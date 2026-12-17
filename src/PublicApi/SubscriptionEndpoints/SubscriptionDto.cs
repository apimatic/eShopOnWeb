using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int? SubscriptionId { get; set; }

    public int? CustomerId { get; set; }

    public string? Reference { get; set; }

    public string? ProductHandle { get; set; }

    public string? ProductName { get; set; }

    public long? PriceInCents { get; set; }

    public decimal? Price { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public string? State { get; set; }

    public System.DateTimeOffset? NextBillingDate { get; set; }

    public string? Currency { get; set; }
}
