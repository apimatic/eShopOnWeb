using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>true when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public string? PaidBasis { get; set; }
    public decimal BalanceDue { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public int? ComponentId { get; set; }
    public string? ComponentName { get; set; }
    public string? Unit { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
}

public class UsageDayDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<UsageEntryDto> Usages { get; set; } = new();
    public Dictionary<string, decimal> TotalsByComponent { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}
