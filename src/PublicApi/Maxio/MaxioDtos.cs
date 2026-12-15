using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public int? ProductFamilyId { get; set; }
    public string? ProductFamilyHandle { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string State { get; set; } = string.Empty;
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public string? ProductHandle { get; set; }
    public string? CustomerReference { get; set; }
}

public class CurrencyPriceDto
{
    public int ProductPricePointId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
}

public class UsageDayDto
{
    public DateOnly Date { get; set; }
    public bool Truncated { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageEntryDto> Usages { get; set; } = new();
}

public class UsageEntryDto
{
    public long Id { get; set; }
    public decimal? Quantity { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
