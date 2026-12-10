using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int? Id, string? Handle, string? Name, decimal Price, int? Interval, string? IntervalUnit, string? Brand);

public record ListPlansResponse(List<PlanDto> Plans);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt);

public record UsageRecordDto(long? Id, decimal Quantity, DateTimeOffset? CreatedAt, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Handle, string? Name, string? Unit, decimal TotalQuantity, List<UsageRecordDto> Records);

public record DayUsageDto(int SubscriptionId, string Date, List<ComponentUsageDto> Components, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? Price, string? Brand, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateDto(int SubscriptionId, string? State, DateTimeOffset? NextBillingAt);
