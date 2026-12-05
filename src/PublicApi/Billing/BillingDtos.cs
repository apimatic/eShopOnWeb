using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Brand { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int? DefaultPricePointId { get; set; }
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the catalog was larger than the app reads; the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int? PlanId { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public bool PaidCheckComplete { get; set; } = true;
    public decimal BalanceDue { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? PlanHandleOrHandle => string.IsNullOrWhiteSpace(PlanHandle) ? Handle : PlanHandle;
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? ComponentName { get; set; }
    public string? UnitName { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageEntryDto> Usages { get; set; } = new();
}

public class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<ComponentUsageDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
    public int? BrandId { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class CurrencyPriceDto
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
    public string? Role { get; set; }
}

public class CurrencyPricesResponse
{
    public int PlanId { get; set; }
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
}
