using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Name, string Handle, decimal MonthlyPrice, long PriceInCents,
    int? Interval, string? IntervalUnit, string? Brand);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? NewPlanHandle);

public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, bool Paid,
    long BalanceInCents, DateTimeOffset? NextBillingAt);

public record UsageRecordDto(long? Id, DateTimeOffset? RecordedAt, decimal Quantity, string? Memo);
public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageRecordDto> Records, bool IsComplete);
public record UsageResponse(string Date, int SubscriptionId, IReadOnlyList<UsageComponentDto> Components, bool IsComplete);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record CurrencyPriceResponse(int PlanId, string Currency, double Price);
public record NextBillingDateRequest(string? Date);
public record NextBillingDateResponse(int SubscriptionId, string NextBillingDate);
