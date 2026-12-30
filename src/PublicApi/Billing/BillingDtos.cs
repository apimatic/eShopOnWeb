using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, decimal Price, int? Interval,
    string? IntervalUnit, string? Brand, int? BrandId);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string? State, bool Paid,
    long BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt, DateTimeOffset? AutomaticallyResumeAt);

public record UsageRowDto(long? Id, decimal? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Handle, string? Name, string? UnitName,
    decimal TotalQuantity, IReadOnlyList<UsageRowDto> Usages);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components,
    bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? Date);
