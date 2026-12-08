using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal MonthlyPrice => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }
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
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public long BalanceInCents { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionDetailResponse : BaseResponse
{
    public SubscriptionDetailResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDetailResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
    public List<UsageEntryDto> Usages { get; set; } = new();
}

public class SubscriptionUsageResponse : BaseResponse
{
    public SubscriptionUsageResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionUsageResponse() { }
    public string Date { get; set; } = string.Empty;
    public List<ComponentUsageDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class AdminPlanResponse : BaseResponse
{
    public AdminPlanResponse(Guid correlationId) : base(correlationId) { }
    public AdminPlanResponse() { }
    public PlanDto Plan { get; set; } = new();
}

public class CurrencyPriceDto
{
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? FormattedPrice { get; set; }
    public string? Role { get; set; }
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceResponse(Guid correlationId) : base(correlationId) { }
    public CurrencyPriceResponse() { }
    public int PlanId { get; set; }
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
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
    /// <summary>Name of one of the brands in the shop's catalog.</summary>
    public string? Brand { get; set; }
    /// <summary>Alternatively the id of a catalog brand.</summary>
    public int? CatalogBrandId { get; set; }
}

public class CreateCurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class SetNextBillingDateRequest : BaseRequest
{
    /// <summary>YYYY-MM-DD</summary>
    public string? Date { get; set; }
}
