using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class CurrencyPriceDto
{
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int BrandId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the walk over Maxio's pages stopped at the application cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string State { get; set; } = string.Empty;
    public int? PlanId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public decimal Balance { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? AutomaticallyResumeAt { get; set; }
}

public class SubscriptionDetailResponse : BaseResponse
{
    public SubscriptionDetailResponse(Guid correlationId, SubscriptionDto subscription) : base(correlationId) { Subscription = subscription; }
    public SubscriptionDetailResponse() { }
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

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public bool Truncated { get; set; }
}

public class DailyUsageResponse : BaseResponse
{
    public DailyUsageResponse(Guid correlationId) : base(correlationId) { }
    public DailyUsageResponse() { }
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<UsageComponentDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    /// <summary>Monthly price in the site's primary currency.</summary>
    public decimal? Price { get; set; }
    public int? BrandId { get; set; }
    /// <summary>Brand name (or id as text); alternative to BrandId.</summary>
    public string? Brand { get; set; }
}

public class PlanResponse : BaseResponse
{
    public PlanResponse(Guid correlationId, PlanDto plan) : base(correlationId) { Plan = plan; }
    public PlanResponse() { }
    public PlanDto Plan { get; set; } = new();
}

public class CreateCurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class SetNextBillingDateRequest : BaseRequest
{
    /// <summary>YYYY-MM-DD</summary>
    public string? Date { get; set; }
}

public class NextBillingDateResponse : BaseResponse
{
    public NextBillingDateResponse(Guid correlationId) : base(correlationId) { }
    public NextBillingDateResponse() { }
    public int SubscriptionId { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}
