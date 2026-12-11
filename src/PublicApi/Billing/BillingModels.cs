using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(string Handle, string Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit, string? Brand);
public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents, bool Paid,
    string? Currency, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity, int Records, bool Truncated);
public record UsageResponseDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? Price, int? BrandId, string? Brand);
public record CreatePlanResponse(int PlanId, string? Handle, string? Name, long PriceInCents, string Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record CurrencyPriceResponse(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateRequest(string? NextBillingDate);
public record NextBillingDateResponse(int SubscriptionId, string NextBillingDate, SubscriptionDto Subscription);
