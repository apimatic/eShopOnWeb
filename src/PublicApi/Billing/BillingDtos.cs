using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, string? Currency, int BrandId, string? Brand);
public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int SubscriptionId,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageLineDto(int ComponentId, string? Name, string? Unit, decimal Quantity);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageLineDto> Usage, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDateRequest(DateOnly? Date);
public record NextBillingDateDto(int SubscriptionId, DateOnly Date, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt);
