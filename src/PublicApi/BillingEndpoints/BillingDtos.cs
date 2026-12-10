using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, decimal MonthlyPrice,
    int? BrandId, string? Brand);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);

public record SubscriptionPlanDto(int? Id, string? Handle, string? Name);

public record SubscriptionDto(int Id, string? State, SubscriptionPlanDto Plan, decimal BalanceDue,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt, bool? Paid);

public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int ComponentId, string? Name, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries,
    bool Truncated);

public record UsageResponseDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, JsonElement Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDateRequest(string? Date);
