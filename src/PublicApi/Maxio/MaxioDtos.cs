using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public sealed class PlanDto
{
    public int Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? ProductFamilyId { get; set; }
    public string? ProductFamilyName { get; set; }
    public int? DefaultProductPricePointId { get; set; }
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? BalanceInCents { get; set; }
    public bool Paid { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? Currency { get; set; }
}

public sealed class UsageDto
{
    public DateOnly Date { get; set; }
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
}

public sealed class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public List<UsageRecordDto> Usages { get; set; } = new();
}

public sealed class UsageRecordDto
{
    public long? Id { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed class CurrencyPriceDto
{
    public int ProductId { get; set; }
    public int ProductPricePointId { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? Role { get; set; }
}
