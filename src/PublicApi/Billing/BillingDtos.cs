using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string? Interval { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the listing stopped at its safety ceiling and more plans may exist.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int? PlanId { get; set; }
    /// <summary>True when the shopper owes nothing on this subscription.</summary>
    public bool Paid { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public decimal? Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageEntryDto> Entries { get; set; } = new();
    public bool Truncated { get; set; }
}

public class UsageDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<ComponentUsageDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
}

public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanBody
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public int? BrandId { get; set; }
}

public class CurrencyPriceBody
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateBody
{
    public string? Date { get; set; }
}
