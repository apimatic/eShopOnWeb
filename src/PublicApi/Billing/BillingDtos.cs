using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? MonthlyPriceInCents { get; set; }
    public decimal? MonthlyPrice => MonthlyPriceInCents.HasValue ? MonthlyPriceInCents.Value / 100m : null;
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short at the page cap.</summary>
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
    /// <summary>true when not every open invoice could be read, so Paid was forced to false.</summary>
    public bool PaidIsConservative { get; set; }
    public long? BalanceInCents { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public string? Note { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Total { get; set; }
    public bool Truncated { get; set; }
    public List<UsageEntryDto> Entries { get; set; } = new();
}

public class UsageForDayDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public List<ComponentUsageDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class NextBillingDto
{
    public int SubscriptionId { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}
