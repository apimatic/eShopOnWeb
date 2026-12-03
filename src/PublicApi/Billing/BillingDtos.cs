using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, decimal MonthlyPrice, int? BrandId, string? Brand);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record SubscriptionDto(
    int Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    bool PaidCheckComplete,
    long? BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt,
    DateTimeOffset? OnHoldAt);

public record UsageEntryDto(long? UsageId, int? ComponentId, string? ComponentHandle, string? ComponentName, string? Quantity, DateTimeOffset? RecordedAt, string? Memo);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<UsageEntryDto> Usage, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateRequest(string? Date);
