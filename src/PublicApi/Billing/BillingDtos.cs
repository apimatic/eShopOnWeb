using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Brand { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the list was cut short; the plans listed are still valid.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public string? State { get; set; }
    /// <summary>Only on the subscription page: true when nothing is owed on the subscription.</summary>
    public bool? Paid { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public string? PendingPlanHandle { get; set; }
}

public class UsageRecordDto
{
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public bool Truncated { get; set; }
    public List<UsageRecordDto> Records { get; set; } = new();
}

public class UsageDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public bool Truncated { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class SwitchPlanRequest { public string? PlanHandle { get; set; } }
public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}
public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}
public class NextBillingDateRequest { public string? Date { get; set; } }
