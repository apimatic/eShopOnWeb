using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string Handle, string Name, decimal MonthlyPrice, int? Interval, string? IntervalUnit, string? Brand);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record UsageComponentDto(int? ComponentId, string? Name, string? UnitName, decimal Quantity);

public record UsageResponse(int SubscriptionId, string Date, decimal TotalQuantity,
    IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? Date);
