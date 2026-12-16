using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record PlanDto(
    int? Id,
    string? Handle,
    string? Name,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? ProductFamilyHandle,
    string? ProductFamilyName);

public sealed record PlanListResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public sealed record SubscriptionDto(
    int? Id,
    string? State,
    bool Paid,
    long? BalanceInCents,
    string? ProductHandle,
    string? ProductName,
    DateTimeOffset? CurrentPeriodEndsAt,
    string? Currency);

public sealed record UsageComponentDto(
    int? ComponentId,
    string? ComponentName,
    int Quantity,
    int UsageCount);

public sealed record UsageDayResult(
    string Date,
    IReadOnlyList<UsageComponentDto> Components,
    int TotalQuantity,
    bool Truncated);

public sealed record CurrencyPriceDto(
    int? Id,
    string? Currency,
    double? Price,
    string? Role);

public sealed record CreatePlanInput(string Name, decimal MonthlyPrice, int BrandId, string? Brand, string? Description);

public sealed record SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
}

public sealed record SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
}

public sealed record CreatePlanRequest
{
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
    public string? Brand { get; set; }
    public string? Description { get; set; }
}

public sealed record CurrencyPriceRequest
{
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
}

public sealed record NextBillingDateRequest
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
}
