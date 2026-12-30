using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, decimal MonthlyPrice, int? Interval, string? IntervalUnit, string? Brand, int? BrandId);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool? Paid,
    decimal? BalanceDue,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? CreatedAt,
    string? Note = null);

public record UsageRow(long? Id, string? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageRow> Usages, bool Truncated);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, string? State);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
