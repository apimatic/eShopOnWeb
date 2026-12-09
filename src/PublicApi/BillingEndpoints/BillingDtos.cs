using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse() { }
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }

    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the page cap stopped the walk of the Maxio product list.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription; null when not computed.</summary>
    public bool? Paid { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
}

public class SubscriptionDetailsResponse : BaseResponse
{
    public SubscriptionDetailsResponse() { }
    public SubscriptionDetailsResponse(Guid correlationId) : base(correlationId) { }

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

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class PlanResponse : BaseResponse
{
    public PlanResponse() { }
    public PlanResponse(Guid correlationId) : base(correlationId) { }

    public PlanDto Plan { get; set; } = new();
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceResponse() { }
    public CurrencyPriceResponse(Guid correlationId) : base(correlationId) { }

    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public double Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>Date in the form YYYY-MM-DD.</summary>
    public string? Date { get; set; }
}

public class UsageComponentDto
{
    public int? ComponentId { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public int Records { get; set; }
    public bool Truncated { get; set; }
}

public class UsageDayResponse : BaseResponse
{
    public UsageDayResponse() { }
    public UsageDayResponse(Guid correlationId) : base(correlationId) { }

    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<UsageComponentDto> Components { get; set; } = new();
    /// <summary>True when any component's usage list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}
