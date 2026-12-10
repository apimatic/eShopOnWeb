using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class PlanListResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the page ceiling was hit and the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string State { get; set; } = "";
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>true when nothing is owed on the subscription.</summary>
    public bool Paid { get; set; }
    public decimal BalanceDue { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class UsageRowDto
{
    public long UsageId { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageRowDto> Usages { get; set; } = new();
}

public class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public List<ComponentUsageDto> Components { get; set; } = new();
    /// <summary>True when a page ceiling was hit for some component; see IncompleteComponents.</summary>
    public bool Truncated { get; set; }
    public List<int> IncompleteComponents { get; set; } = new();
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
}
