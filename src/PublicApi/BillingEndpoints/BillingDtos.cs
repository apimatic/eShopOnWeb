using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit, string? Brand, string? BrandHandle);
public record ListPlansResponse(List<PlanDto> Plans);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool? Paid, long? BalanceInCents,
    DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt);

public record UsageComponentDto(int ComponentId, string? Name, string? Handle, decimal Quantity);
public record UsageResponse(int SubscriptionId, string Date, decimal TotalQuantity, List<UsageComponentDto> Components);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(DateOnly? Date);
public record CurrencyPriceDto(string? Currency, double? Price, string? FormattedPrice);
