using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record Shopper(string Key, string? Email);

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit, int? BrandId, string? Brand);

public record ListPlansResponse(List<PlanDto> Plans);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(int SubscriptionId, string State, string PlanHandle, string PlanName, long BalanceInCents, bool Paid,
    DateTimeOffset? NextBillingAt, bool CancelAtEndOfPeriod);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? Unit, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, List<UsageComponentDto> Components, decimal TotalQuantity);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);
