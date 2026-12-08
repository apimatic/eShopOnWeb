using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    /// <summary>Monthly price in the site's main currency.</summary>
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    /// <summary>The catalog brand, for plans created through this API.</summary>
    public int? BrandId { get; set; }

    /// <summary>The Maxio product family of the plan (internal; not part of the answer).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? FamilyId { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }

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

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public long BalanceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
}

public class SubscriptionDetailResponse : BaseResponse
{
    public SubscriptionDetailResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDetailResponse() { }

    public SubscriptionDto? Subscription { get; set; }
}

public class UsageLineDto
{
    public long? UsageId { get; set; }
    public int? ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? ComponentName { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public class UsageResponse : BaseResponse
{
    public UsageResponse(Guid correlationId) : base(correlationId) { }
    public UsageResponse() { }

    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
    public List<UsageLineDto> Usage { get; set; } = new();
    public Dictionary<string, decimal> TotalByComponent { get; set; } = new();
    /// <summary>True when a component's usage was cut short at the page cap.</summary>
    public bool Truncated { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

public class PlanResponse : BaseResponse
{
    public PlanResponse(Guid correlationId) : base(correlationId) { }
    public PlanResponse() { }

    public PlanDto? Plan { get; set; }
}

public class CreateCurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceResponse(Guid correlationId) : base(correlationId) { }
    public CurrencyPriceResponse() { }

    public int PlanId { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class SetNextBillingDateRequest : BaseRequest
{
    /// <summary>Date as yyyy-MM-dd.</summary>
    public DateOnly Date { get; set; }
}
