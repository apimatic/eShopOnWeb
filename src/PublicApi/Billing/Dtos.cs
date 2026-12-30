using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit, string? Brand);

public record PlanListDto(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int? Id, string? State, string? PlanHandle, string? PlanName, long? BalanceInCents, bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);

public record UsageRowDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);

public record ComponentUsageDto(int? ComponentId, string? ComponentName, string? UnitName, decimal TotalQuantity, List<UsageRowDto> Usages);

public record UsageDayDto(int SubscriptionId, string Date, List<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, SubscriptionDto Subscription);
