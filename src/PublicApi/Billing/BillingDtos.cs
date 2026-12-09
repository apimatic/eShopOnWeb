using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit, int? BrandId, string? Brand);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool Truncated);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);

public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);

public record UsageForDayResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int? Id, string? Currency, double? Price, string? FormattedPrice, string? Role);

public record PlanCurrencyPricesResponse(int PlanId, IReadOnlyList<CurrencyPriceDto> CurrencyPrices);

public record NextBillingDateRequest(string? Date);
