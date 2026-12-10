using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, decimal? Price, int? Interval, string? IntervalUnit, string? Brand);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    decimal? BalanceDue,
    bool Paid,
    bool PaidCheckComplete,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, int Records, bool Truncated);

public record UsageResponseDto(string Date, decimal TotalQuantity, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? Price, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price, decimal? TrialPrice, decimal? InitialPrice);

public record CurrencyPriceDto(string? Currency, double? Price, string? FormattedPrice, string? Role);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateResponse(int SubscriptionId, string RequestedDate, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt);
