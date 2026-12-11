using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Currency { get; set; }
    public int BrandId { get; set; }
    public string? BrandName { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription, false when money is still owed.</summary>
    public bool Paid { get; set; }
    public decimal BalanceDue { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int? PlanId { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class UsageEntryDto
{
    public string? Component { get; set; }
    public int? ComponentId { get; set; }
    public string? Unit { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
}

public class UsageDto
{
    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
    public List<UsageEntryDto> Entries { get; set; } = new();
    public Dictionary<string, decimal> TotalsByComponent { get; set; } = new();
    /// <summary>True when a page cap cut the answer short.</summary>
    public bool Truncated { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string? Currency { get; set; }
    public double Price { get; set; }
}
