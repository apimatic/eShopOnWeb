using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, decimal MonthlyPrice, string? Interval, int BrandId);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents,
    bool Paid, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt,
    IReadOnlyList<string>? Warnings = null);

public record UsageRecordDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);
public record UsageComponentDto(int ComponentId, string? Name, decimal? TotalQuantity, IReadOnlyList<UsageRecordDto> Usages);
public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record PlanCreatedDto(int PlanId, string Handle, string Name, long PriceInCents, int BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record CurrencyPriceDto(int PlanId, string Currency, string? FormattedPrice);
public record NextBillingDateRequest(string? Date);
