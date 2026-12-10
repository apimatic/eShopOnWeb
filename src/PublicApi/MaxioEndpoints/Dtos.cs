using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }
    public string? BrandHandle { get; set; }
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    /// <summary>true when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public int? PlanId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public string? NextPlanHandle { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class NotMeteredDto
{
    public int? ComponentId { get; set; }
    public string? Name { get; set; }
    public string? Kind { get; set; }
}

public class UsageRowDto
{
    public long? UsageId { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageRowDto> Usages { get; set; } = new();
}

public class UsageDayDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public decimal TotalQuantity { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
    public List<NotMeteredDto> NotMetered { get; set; } = new();
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class PlanHandleRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? NewPlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Resolve() => PlanHandle ?? NewPlanHandle ?? Handle ?? ProductHandle;
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public decimal? Price { get; set; }
    public string? Brand { get; set; }
    public int? BrandId { get; set; }
    public int? CatalogBrandId { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
}
