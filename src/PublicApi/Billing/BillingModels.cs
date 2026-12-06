using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, decimal Price, int BrandId, string? Brand, string Interval);

public record ListPlansResponse(List<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int Id,
    string State,
    int? PlanId,
    string? PlanHandle,
    string? PlanName,
    long? BalanceInCents,
    bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? RecordedAt, decimal Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Name, string? Unit, decimal TotalQuantity, List<UsageEntryDto> Entries);

public record UsageResponse(int SubscriptionId, string Date, List<ComponentUsageDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? NextBillingDate);
