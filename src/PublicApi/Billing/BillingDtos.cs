using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, string Brand);

public record SubscriptionDto(int SubscriptionId, string PlanHandle, string PlanName, string State, bool Paid,
    bool PaidCheckComplete, decimal? BalanceDue, DateTimeOffset? CurrentPeriodEndsAt);

public record UsageComponentDto(int ComponentId, string? Name, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, bool Complete, IReadOnlyList<int> TruncatedComponents,
    IReadOnlyList<UsageComponentDto> Components, decimal TotalQuantity);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
