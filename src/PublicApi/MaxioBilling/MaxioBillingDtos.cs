using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public sealed record PlanDto(
    int Id,
    string? Handle,
    string? Name,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string? Brand);

public sealed record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public sealed record SubscriptionDto(
    int Id,
    string? State,
    bool Paid,
    long? BalanceInCents,
    string? ProductHandle,
    string? ProductName,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt);

public sealed record UsageComponentDto(
    int ComponentId,
    string? ComponentHandle,
    string? Name,
    string? UnitName,
    decimal Quantity);

public sealed record UsageDayDto(
    int SubscriptionId,
    string Date,
    bool Truncated,
    IReadOnlyList<UsageComponentDto> Components,
    decimal TotalQuantity);

public sealed record CurrencyPriceDto(
    string? Currency,
    double? Price,
    string? Role,
    int? ProductPricePointId);

public sealed record CreatePlanInput(string Name, long MonthlyPriceInCents, int BrandId, string? BrandName = null);
