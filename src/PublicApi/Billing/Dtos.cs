using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal Price, long PriceInCents, string? Currency,
    int? Interval, string? IntervalUnit, string Brand, int? BrandId);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, int? PlanId, string? PlanHandle, string? PlanName, string State, bool Paid,
    long BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, string? Memo, decimal Quantity, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Handle, string? Name, string? Unit, decimal Total,
    IReadOnlyList<UsageEntryDto> Usages, bool Truncated);

public record DayUsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
