using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents, int? Interval, string? IntervalUnit, string? BrandHandle);

public record PlansResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents, bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt, string? Note = null);

public record UsageComponentDto(int ComponentId, string? Name, string? Kind, decimal Quantity, int Records, bool Truncated);

public record UsageResponse(int SubscriptionId, string Date, decimal TotalQuantity, List<UsageComponentDto> Components, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
