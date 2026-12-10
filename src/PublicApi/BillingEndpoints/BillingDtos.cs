using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int? Id, string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit, int? BrandId, string? Brand);
public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record SubscriptionDto(int? Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long? BalanceInCents, string? PaidBasis, System.DateTimeOffset? CurrentPeriodEndsAt, System.DateTimeOffset? CreatedAt);
public record UsageEntryDto(int? ComponentId, string? Component, string? Unit, decimal Quantity);
public record UsageResponseDto(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usage, bool Truncated);
public record CreatePlanRequest(string? Name, decimal? Price, int? BrandId, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record CurrencyPriceDto(int PlanId, string Currency, string? FormattedPrice, double? Price);
public record NextBillingDateRequest(string? Date);
public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);
