using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, decimal MonthlyPrice, int? Interval, string? IntervalUnit, string? Brand, int? BrandId);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    int? PlanId,
    string? PlanHandle,
    string? PlanName,
    decimal? PlanPrice,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    bool Paid,
    string? Note = null);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? Unit, decimal Quantity, bool Truncated);

public record UsageDayDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageComponentDto> Components, bool Truncated, string? Note);

public record SubscribeRequestBody(string? PlanHandle);

public record AddPlanRequestBody(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

public record CurrencyPriceRequestBody(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateRequestBody(string? Date);
