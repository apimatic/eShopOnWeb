using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public List<PlanDto> Plans { get; set; } = new();
}

public class PlanInfoResponse : BaseResponse
{
    public PlanDto Plan { get; set; } = new();
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class CurrencyPriceResponse : BaseResponse
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = "";
    public decimal Price { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>YYYY-MM-DD</summary>
    public string? Date { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public int? PlanId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal Balance { get; set; }
    public bool? Paid { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionInfoResponse : BaseResponse
{
    public SubscriptionDto Subscription { get; set; } = new();
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public string? Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Total { get; set; }
    public List<UsageEntryDto> Usages { get; set; } = new();
}

public class DayUsageResponse : BaseResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = "";
    public List<ComponentUsageDto> Components { get; set; } = new();
}
