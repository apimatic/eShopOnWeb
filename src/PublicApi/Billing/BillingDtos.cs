using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string Brand, decimal MonthlyPrice, bool AlreadySubscribed);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    decimal BalanceDue,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    string? Warning = null);

public record UsageEntryDto(long? Id, DateTimeOffset? RecordedAt, decimal Quantity, string? Memo);

public record UsageComponentDto(int? ComponentId, string? Name, string? UnitName, decimal Quantity, List<UsageEntryDto> Entries);

public record UsageDayDto(int SubscriptionId, string Date, List<UsageComponentDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);
