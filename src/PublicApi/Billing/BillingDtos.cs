using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, int? Interval, string? IntervalUnit, int BrandId, string BrandName);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool? Paid,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt,
    string? CollectionMethod);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries);

public record UsageResponse(string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
