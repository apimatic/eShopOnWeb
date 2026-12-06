using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public decimal MonthlyPrice { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>true when the plan list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class PlanResponse : BaseResponse
{
    public PlanResponse(Guid correlationId) : base(correlationId) { }
    public PlanDto? Plan { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? Status { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }

    /// <summary>true when the shopper owes nothing on the subscription (set by the subscription page only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Paid { get; set; }

    /// <summary>true when a switch crossed brands, so the old plan's components were not carried over.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ComponentsNotMigrated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public int? ComponentId { get; set; }
    public string? ComponentName { get; set; }
    public string? ComponentHandle { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public string? Quantity { get; set; }
    public string? Memo { get; set; }
}

public class UsageResponse : BaseResponse
{
    public UsageResponse(Guid correlationId) : base(correlationId) { }
    public string Date { get; set; } = string.Empty;
    public List<UsageEntryDto> Usage { get; set; } = new();
    /// <summary>true when a usage list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceResponse(Guid correlationId) : base(correlationId) { }
    public CurrencyPriceDto? CurrencyPrice { get; set; }
}
