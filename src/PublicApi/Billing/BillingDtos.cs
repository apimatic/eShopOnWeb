using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, long? PriceInCents, string? Brand, int? Interval, string? IntervalUnit);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    string? State,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt);

public record UsageItemDto(long? Id, int? ComponentId, string? ComponentHandle, string? ComponentName, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<UsageItemDto> Usages, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);
