using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal Price, int? Interval, string? IntervalUnit, int BrandId, string BrandName);
public record PlanListResponse(List<PlanDto> Plans, bool Truncated);
public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record SubscriptionDto(int SubscriptionId, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents, bool? Paid, bool PaidDeterminable, DateTimeOffset? NextBillingAt);
public record UsageEntryDto(long? Id, int? ComponentId, string? ComponentName, string? Memo, DateTimeOffset? CreatedAt, string? Quantity);
public record UsageResponse(string Date, List<UsageEntryDto> Usage, bool Truncated);
public record CreatePlanRequest(string? Name, decimal? Price, int? BrandId);
public record CreatePlanResponse(int PlanId, string Handle, string Name, decimal Price, int BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record CurrencyPriceResponse(int PlanId, string Currency, decimal Price);
public record NextBillingDateRequest(string? Date);
public record NextBillingDateResponse(int SubscriptionId, string NextBillingDate);
