using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Brand { get; set; } = "";
    public decimal MonthlyPrice { get; set; }
    public string? Currency { get; set; }
}

public class PlanListResponse
{
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();
    /// <summary>True when a brand's plan list hit the page ceiling and may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public string? State { get; set; }
    /// <summary>true when the shopper owes nothing on the subscription (only set on the subscription page).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Paid { get; set; }
    public decimal BalanceDue { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Warning { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? Memo { get; set; }
    public decimal Quantity { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Total { get; set; }
    public IReadOnlyList<UsageEntryDto> Entries { get; set; } = Array.Empty<UsageEntryDto>();
}

public class UsageResponse
{
    public string Date { get; set; } = "";
    public IReadOnlyList<ComponentUsageDto> Components { get; set; } = Array.Empty<ComponentUsageDto>();
    /// <summary>True when a component's usage list hit the page ceiling and may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public decimal Price { get; set; }
}

public class NextBillingDateDto
{
    public int SubscriptionId { get; set; }
    public string NextBillingDate { get; set; } = "";
}
