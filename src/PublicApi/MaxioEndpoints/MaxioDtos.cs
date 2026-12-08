using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public class PlanDto
{
    public int PlanId { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan catalogue was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public decimal BalanceDue { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
}

public class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<UsageComponentDto> Components { get; set; } = new();
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    /// <summary>Alias of <see cref="MonthlyPrice"/>.</summary>
    public decimal? Price { get; set; }
    public int? BrandId { get; set; }
    /// <summary>Catalog brand name (or numeric id).</summary>
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class CurrencyPriceDto
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class PlanCurrencyPricesResponse
{
    public int PlanId { get; set; }
    public string? Handle { get; set; }
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>YYYY-MM-DD</summary>
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
}
