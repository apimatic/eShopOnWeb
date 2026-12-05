using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, long PriceInCents, int? BrandId, string? BrandName);

public class ListPlansResponse : BaseResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short at the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionDto : BaseResponse
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long BalanceInCents { get; set; }
    /// <summary>true when nothing is owed on the subscription; false when money is still owed.</summary>
    public bool Paid { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
}

public class UsageResponse : BaseResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
    /// <summary>True when a page cap cut the walk short: the totals are then a lower bound.</summary>
    public bool Truncated { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? BrandId { get; set; }
    public string? Description { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class CurrencyPriceDto : BaseResponse
{
    public int PlanId { get; set; }
    public int? CurrencyPriceId { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>YYYY-MM-DD</summary>
    public string? Date { get; set; }
}
