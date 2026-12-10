using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, string? Currency, int? BrandId, string? Brand, IReadOnlyList<CurrencyPriceDto>? CurrencyPrices = null);

public record CurrencyPriceDto(string Currency, decimal Price);

public record SubscriptionDto(
    int SubscriptionId,
    string State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long? BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? AutomaticallyResumeAt);

public record UsageEntryDto(long? UsageId, DateTimeOffset? RecordedAt, string? Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Name, string? Handle, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);

public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record BrandPlanInput(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);
