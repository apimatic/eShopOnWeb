using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit,
    int? BrandId, string? Brand, int? DefaultPricePointId);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, long? BalanceInCents,
    bool? Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);

public record UsageItemDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal Total,
    IReadOnlyList<UsageItemDto> Usages, bool Truncated);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int? PlanId, int? PricePointId, string? Currency, double? Price, string? FormattedPrice);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateResponse(int SubscriptionId, string State, string NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt);
