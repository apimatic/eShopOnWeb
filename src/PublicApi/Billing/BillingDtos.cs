using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record CurrencyPriceDto(string Currency, decimal Price);

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int? BrandId, string? Brand,
    IReadOnlyList<CurrencyPriceDto> CurrencyPrices);

public record SubscriptionDto(int Id, string PlanHandle, string PlanName, string State, bool Paid, decimal BalanceOwed,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, bool PaidCheckComplete = true);

public record UsageEntryDto(long? Id, string Quantity, DateTimeOffset? RecordedAt, string? Memo);

public record ComponentUsageDto(int ComponentId, string Name, string? Unit, decimal TotalQuantity, bool Truncated,
    IReadOnlyList<UsageEntryDto> Usages);

public record DayUsageDto(int SubscriptionId, string Date, string TimeZone, IReadOnlyList<ComponentUsageDto> Components);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
