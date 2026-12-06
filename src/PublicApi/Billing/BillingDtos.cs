using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanListResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the list was cut short (page cap); the plan list is then incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? BalanceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    /// <summary>true when nothing is owed on the subscription; false when money is still owed. Only set by the subscription page.</summary>
    public bool? Paid { get; set; }
    /// <summary>false when the invoice scan was cut short, in which case Paid is false.</summary>
    public bool? PaidComplete { get; set; }
    public string? Note { get; set; }
}

public class UsageComponentDto
{
    public int? ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageItemDto> Usages { get; set; } = new();
}

public class UsageItemDto
{
    public long? Id { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
}

public class UsageResponseDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public List<UsageComponentDto> Components { get; set; } = new();
    /// <summary>false when a usage list hit the page cap and the answer is partial.</summary>
    public bool Complete { get; set; } = true;
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string? Currency { get; set; }
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>yyyy-MM-dd</summary>
    public string? Date { get; set; }
}
