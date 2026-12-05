using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, decimal? Price, int? Interval, string? IntervalUnit, string? Brand);
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int? Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, DateTimeOffset? NextAssessmentAt);
public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);
public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName, decimal Quantity, IReadOnlyList<UsageEntryDto> Usages);
public record UsageDayDto(string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int? Id, string? Currency, double? Price);
public record NewPlanDto(int? PlanId, string? Handle, string? Name, decimal Price, string Brand);
