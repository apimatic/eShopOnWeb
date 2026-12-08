using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, int Interval, string? IntervalUnit, string? Brand);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated, int? NextPage);

public record SubscriptionDto(int SubscriptionId, string? State, string? PlanHandle, string? PlanName, bool? Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, string? State);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record SubscribeRequest(string? PlanHandle);

public record SwitchRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);
