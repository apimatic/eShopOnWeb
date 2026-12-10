using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents, int? Interval, string? IntervalUnit, string? Brand);
public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, bool Paid, bool PaidUndetermined,
    long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt, int? ComponentId, string? ComponentName);
public record UsageResponse(string Date, IReadOnlyList<UsageEntryDto> Usages, bool Truncated);
public record CurrencyPriceDto(string Currency, double? Price, string? Role);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? NextBillingDate);
