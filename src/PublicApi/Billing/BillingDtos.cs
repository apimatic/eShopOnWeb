using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, string Interval, string? Brand);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long BalanceInCents,
    bool Paid,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Handle, string? Name, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, string RequestedDate, DateTimeOffset? NextBillingAt);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand, int? BrandId, string? Description);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);
