using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string Brand { get; set; } = string.Empty;
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan catalog was too large to read completely.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public string? State { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public decimal BalanceDue { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}

public class SubscriptionDetailsResponse : BaseResponse
{
    public SubscriptionDetailsResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDetailsResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class UsageRecordDto
{
    public long? Id { get; set; }
    public decimal? Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageRecordDto> Usages { get; set; } = new();
}

public class UsageDayDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<UsageComponentDto> Components { get; set; } = new();
    /// <summary>True when more usage exists than could be read.</summary>
    public bool Truncated { get; set; }
}

public class UsageForDayResponse : BaseResponse
{
    public UsageForDayResponse(Guid correlationId) : base(correlationId) { }
    public UsageForDayResponse() { }
    public UsageDayDto Usage { get; set; } = new();
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class PlanResponse : BaseResponse
{
    public PlanResponse(Guid correlationId) : base(correlationId) { }
    public PlanResponse() { }
    public PlanDto Plan { get; set; } = new();
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceResponse(Guid correlationId) : base(correlationId) { }
    public CurrencyPriceResponse() { }
    public CurrencyPriceDto CurrencyPrice { get; set; } = new();
}

public class NextBillingRequest : BaseRequest
{
    public string? Date { get; set; }
}

public class NextBillingDto
{
    public int SubscriptionId { get; set; }
    public DateTimeOffset NextBillingAt { get; set; }
}

public class NextBillingResponse : BaseResponse
{
    public NextBillingResponse(Guid correlationId) : base(correlationId) { }
    public NextBillingResponse() { }
    public NextBillingDto NextBilling { get; set; } = new();
}
