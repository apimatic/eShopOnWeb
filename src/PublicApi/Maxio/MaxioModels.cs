using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, decimal Price, int Interval, string IntervalUnit,
    string? Brand, string? BrandHandle, string? Currency);

public record PlanListResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string State, bool Paid, string? PlanHandle, string? PlanName, int? PlanId,
    string? PaymentCollectionMethod, long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt, bool? CancelAtEndOfPeriod);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity,
    IReadOnlyList<UsageEntryDto> Entries);

public record UsageResult(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
