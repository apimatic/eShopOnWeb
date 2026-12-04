using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, string? Currency, int? Interval, string? IntervalUnit, string? Brand);

public record SubscribeRequestBody(string? PlanHandle);

public record SwitchRequestBody(string? PlanHandle);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    decimal BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    string? Currency);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, IReadOnlyList<UsageEntryDto> Usages);

public record DayUsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

public record CreatePlanRequestBody(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequestBody(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateRequestBody(string? Date);
