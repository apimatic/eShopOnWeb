using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed record PlanDto(int PlanId, string Handle, string Name, decimal Price, int? Interval, string? IntervalUnit, int BrandId, string Brand);

public sealed record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public sealed record SubscriptionDto(
    int SubscriptionId,
    string State,
    int? PlanId,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    decimal BalanceDue,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

public sealed record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public sealed record UsageEntryDto(long? UsageId, DateTimeOffset? RecordedAt, decimal Quantity, string? Memo);

public sealed record ComponentUsageDto(int ComponentId, string? Handle, string? Name, string? Unit, decimal Total, bool Truncated, IReadOnlyList<UsageEntryDto> Entries);

public sealed record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);
