using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public string? Interval { get; set; }
    public int? BrandId { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();

    /// <summary>False when the listing stopped at the page cap and more plans may exist.</summary>
    public bool Complete { get; set; } = true;
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public PlanSummaryDto? Plan { get; set; }
    public decimal BalanceOwed { get; set; }

    /// <summary>true when the shopper owes nothing on the subscription; only set on the subscription page.</summary>
    public bool? Paid { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}

public class PlanSummaryDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public decimal Quantity { get; set; }
    public int? OverageQuantity { get; set; }
    public string? Memo { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageEntryDto> Usages { get; set; } = new();
    public bool Complete { get; set; } = true;
}

public class UsageDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<ComponentUsageDto> Components { get; set; } = new();
    public bool Complete { get; set; } = true;
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}
