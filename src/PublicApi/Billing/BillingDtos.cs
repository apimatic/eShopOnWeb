using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan catalog was too large to read completely.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public string? State { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionViewResponse : BaseResponse
{
    public SubscriptionViewResponse(Guid correlationId, SubscriptionDto subscription) : base(correlationId)
    {
        Subscription = subscription;
    }
    public SubscriptionDto Subscription { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public string? Quantity { get; set; }
    public string? Memo { get; set; }
}

public class ComponentUsageDto
{
    public int ComponentId { get; set; }
    public string? ComponentName { get; set; }
    public string? ComponentHandle { get; set; }
    public decimal? TotalQuantity { get; set; }
    public List<UsageEntryDto> Usages { get; set; } = new();
}

public class UsageDayResponse : BaseResponse
{
    public UsageDayResponse(Guid correlationId) : base(correlationId) { }
    public string Date { get; set; } = string.Empty;
    public List<ComponentUsageDto> Components { get; set; } = new();
    /// <summary>True when a component had more usage records than the app reads.</summary>
    public bool Truncated { get; set; }
}

public class NextBillingDateResponse : BaseResponse
{
    public NextBillingDateResponse(Guid correlationId) : base(correlationId) { }
    public int SubscriptionId { get; set; }
    public string RequestedDate { get; set; } = string.Empty;
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
}

public class PlanResponse : BaseResponse
{
    public PlanResponse(Guid correlationId, PlanDto plan) : base(correlationId)
    {
        Plan = plan;
    }
    public PlanDto Plan { get; set; }
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceResponse(Guid correlationId) : base(correlationId) { }
    public int PlanId { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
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
    public string? Brand { get; set; }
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
