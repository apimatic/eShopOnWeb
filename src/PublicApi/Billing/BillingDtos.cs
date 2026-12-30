using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, string? Brand, int? Interval, string? IntervalUnit);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    decimal BalanceDue,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    bool Existing = false);

public record UsageEntryDto(long? Id, string Component, string? ComponentHandle, decimal Quantity, DateTimeOffset? RecordedAt, string? Memo);

public record UsageResponse(int SubscriptionId, string Date, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usage, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateResponse(int SubscriptionId, string Date, DateTimeOffset NextBillingAt);
