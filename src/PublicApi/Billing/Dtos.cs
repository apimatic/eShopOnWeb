using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, decimal Price, string? Brand, int? Interval, string? IntervalUnit);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long BalanceInCents,
    bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageRecordDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, IReadOnlyList<UsageRecordDto> Records, decimal? Total);

public record SubscriptionUsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateResponse(int SubscriptionId, string NextBillingDate);
