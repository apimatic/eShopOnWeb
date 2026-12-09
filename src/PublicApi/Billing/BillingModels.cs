using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, string? Brand, int? BrandId);

public record ListPlansResponse(List<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int? Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, bool? Paid);

public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, decimal? TotalQuantity, List<UsageEntryDto> Usages, bool Truncated);

public record DailyUsageResponse(int SubscriptionId, string Date, List<ComponentUsageDto> Components);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(string? Currency, double? Price, string? FormattedPrice);

public record NextBillingDateRequest(string? Date);
