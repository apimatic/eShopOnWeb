using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, int? Interval, string? IntervalUnit, string? Brand);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    decimal BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);

public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, DateTimeOffset? NextBillingAt, string? State);
