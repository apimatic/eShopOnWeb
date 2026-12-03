using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit, int? BrandId, string? Brand);

public record PlansResult(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, int? ComponentId, string? ComponentName, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity);

public record UsageResult(int SubscriptionId, DateOnly Date, List<UsageComponentDto> Components, List<UsageEntryDto> Entries, bool Truncated);

public record CurrencyPriceDto(int PlanId, int PricePointId, string Currency, decimal Price);
