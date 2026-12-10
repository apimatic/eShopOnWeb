using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, decimal? Price,
    int? Interval, string? IntervalUnit, string? Brand, bool Subscribable);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscriptionDto(int? Id, string? State, int? PlanId, string? PlanHandle, string? PlanName,
    DateTimeOffset? CurrentPeriodEndsAt, long BalanceInCents, bool Paid, DateTimeOffset? CanceledAt, string? Currency);

public record UsageComponentDto(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName,
    decimal Quantity, bool IsComplete);

public record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageComponentDto> Components, bool IsComplete);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt);

public record SubscribeRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand, string? Description);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);
