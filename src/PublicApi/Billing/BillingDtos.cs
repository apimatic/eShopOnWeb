using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit, string? Brand);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int? SubscriptionId,
    string? State,
    bool Paid,
    long BalanceInCents,
    string? PlanHandle,
    string? PlanName,
    int? PlanId,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, decimal? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand, string? Description);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceResponse(int PlanId, string Currency, double Price);

public record NextBillingDateRequest(DateOnly? Date);

public record NextBillingDateResponse(int SubscriptionId, string NextBillingDate);
