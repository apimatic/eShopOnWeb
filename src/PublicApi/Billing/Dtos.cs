using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, int BrandId, string BrandName, decimal MonthlyPrice, int? Interval, string? IntervalUnit);

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }

    public List<PlanDto> Plans { get; set; } = new();

    /// <summary>False when the list was cut short (a Maxio page cap was reached).</summary>
    public bool Complete { get; set; } = true;
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }

    /// <summary>true when the shopper owes nothing on the subscription.</summary>
    public bool Paid { get; set; }
    public long BalanceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? AutomaticallyResumeAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public List<string> Warnings { get; set; } = new();
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Unit { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageEntryDto> Entries { get; set; } = new();
}

public class UsageDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<UsageComponentDto> Components { get; set; } = new();

    /// <summary>True when a Maxio page cap was reached and the usage listed may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);
