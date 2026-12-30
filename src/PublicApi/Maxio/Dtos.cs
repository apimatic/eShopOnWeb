using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, decimal? Price, int? Interval, string? IntervalUnit, string? Brand, int? DefaultPricePointId);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, PlanRef? Plan, DateTimeOffset? NextBillingAt, decimal BalanceDue, bool Paid, DateTimeOffset? CanceledAt);

public record PlanRef(int? Id, string? Handle, string? Name);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, decimal Total);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDto(int SubscriptionId, DateTimeOffset? NextBillingAt, string? State);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
