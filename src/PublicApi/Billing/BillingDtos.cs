using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, int? Interval, string? IntervalUnit, string? Brand);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? NextBillingDate);

public record SubscriptionDto(
    int SubscriptionId,
    string? State,
    bool Paused,
    bool Paid,
    bool PaidCheckIncomplete,
    string? PlanHandle,
    string? PlanName,
    long? BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageComponentDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity, bool Truncated);

public record UsageDto(int SubscriptionId, string Date, decimal Total, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);
