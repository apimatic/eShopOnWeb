using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, int? BrandId, string? BrandName, IReadOnlyList<CurrencyPriceDto>? CurrencyPrices = null);

public record CurrencyPriceDto(string Currency, decimal Price);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string State,
    string PlanHandle,
    string PlanName,
    bool Paid,
    decimal BalanceDue,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    string? Note = null);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries);

public record UsageDayDto(int SubscriptionId, string Date, string TimeZoneNote, bool Truncated, IReadOnlyList<ComponentUsageDto> Components);

public record ErrorDto(string Error);
