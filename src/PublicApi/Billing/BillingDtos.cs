using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the list of plans was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public decimal BalanceDue { get; set; }
    /// <summary>True when the open invoices could not all be read; <see cref="Paid"/> is then false.</summary>
    public bool InvoicesTruncated { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionResponseDto : BaseResponse
{
    public SubscriptionResponseDto(Guid correlationId, SubscriptionDto subscription) : base(correlationId)
    {
        Subscription = subscription;
    }
    public SubscriptionDto Subscription { get; set; }
}

public class UsageRecordDto
{
    public long? UsageId { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
}

public class ComponentUsageDto
{
    public int? ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public List<UsageRecordDto> Usages { get; set; } = new();
}

public class UsageResponse : BaseResponse
{
    public UsageResponse(Guid correlationId) : base(correlationId) { }
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<ComponentUsageDto> Components { get; set; } = new();
    /// <summary>True when usage was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int? Id { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
}

public class PlanResponse : BaseResponse
{
    public PlanResponse(Guid correlationId, PlanDto plan) : base(correlationId) { Plan = plan; }
    public PlanDto Plan { get; set; }
}

public class CurrencyPricesResponseDto : BaseResponse
{
    public CurrencyPricesResponseDto(Guid correlationId) : base(correlationId) { }
    public int PlanId { get; set; }
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
}
