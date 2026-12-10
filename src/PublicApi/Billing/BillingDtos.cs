using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal MonthlyPrice { get; set; }
    public string Brand { get; set; } = "";
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False when the page cap was hit and the list may be incomplete.</summary>
    public bool Complete { get; set; } = true;
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public string? State { get; set; }
    /// <summary>true when the shopper owes nothing on this subscription; false when money is still owed.</summary>
    public bool Paid { get; set; }
    public string? PaidReason { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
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
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public decimal Quantity { get; set; }
    public bool Complete { get; set; } = true;
    public List<UsageEntryDto> Entries { get; set; } = new();
}

public class UsageForDayDto
{
    public string Date { get; set; } = "";
    public string TimeZoneNote { get; set; } = "The day is the calendar day of the Maxio site's time zone.";
    public bool Complete { get; set; } = true;
    public List<ComponentUsageDto> Components { get; set; } = new();
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public decimal Price { get; set; }
}

public class SubscribeRequest { public string? PlanHandle { get; set; } }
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
public class NextBillingDateRequest { public DateTime? Date { get; set; } }
