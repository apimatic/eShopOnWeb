using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string Interval { get; set; } = "1 month";
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
}

public class PlanResponse : BaseResponse
{
    public PlanResponse(Guid correlationId) : base(correlationId) { }
    public PlanDto? Plan { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public int? PlanId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long BalanceInCents { get; set; }
    /// <summary>true when the shopper owes nothing on the subscription, false when they still owe money.</summary>
    public bool Paid { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
}

public class SubscriptionResult : BaseResponse
{
    public SubscriptionResult(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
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
    public decimal? Price { get; set; }
    /// <summary>The catalog brand: its id (number) or its exact name.</summary>
    public JsonElement Brand { get; set; }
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
    public string? FormattedPrice { get; set; }
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceResponse(Guid correlationId) : base(correlationId) { }
    public int PlanId { get; set; }
    public CurrencyPriceDto? CurrencyPrice { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>yyyy-MM-dd (site local) or a full ISO-8601 instant with offset.</summary>
    public string? Date { get; set; }
}

public class UsageEntryDto
{
    public DateTimeOffset? At { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public List<UsageEntryDto> Entries { get; set; } = new();
}

public class DayUsageResponse : BaseResponse
{
    public DayUsageResponse(Guid correlationId) : base(correlationId) { }
    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<ComponentUsageDto> Components { get; set; } = new();
}
