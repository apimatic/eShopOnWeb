using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class PlanListResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    /// <summary>Null when not computed (everything but the subscription page).</summary>
    public bool? Paid { get; set; }
    /// <summary>False when the invoices could not all be read, in which case Paid is false.</summary>
    public bool? PaidCheckComplete { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageEntryDto> Usages { get; set; } = new();
    public bool Truncated { get; set; }
}

public class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public List<UsageComponentDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}
