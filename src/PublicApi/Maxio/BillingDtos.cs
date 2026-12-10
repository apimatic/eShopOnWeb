using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int? Interval, string? IntervalUnit, string? Brand, string? Description);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribedPlanDto(int? Id, string? Handle, string? Name, string? Brand);

public record SubscriptionDto(
    int Id,
    string? State,
    bool Paid,
    long? BalanceInCents,
    SubscribedPlanDto Plan,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    bool CancelAtEndOfPeriod,
    DateTimeOffset? DelayedCancelAt,
    DateTimeOffset? AutomaticallyResumeAt,
    string? PaymentCollectionMethod);

public record UsageComponentDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity, int Records);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, string? Warning);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);
