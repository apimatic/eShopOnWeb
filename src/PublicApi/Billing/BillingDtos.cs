using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents,
    decimal? Price, int? Interval, string? IntervalUnit);

public record PlanListResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, int? PlanId, bool Paid,
    bool PaidCheckComplete, long BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageComponentDto(int? ComponentId, string? Handle, string? Name, string? UnitName, string? Kind,
    decimal Quantity, bool Truncated);

public record UsageResponse(int SubscriptionId, string Date, List<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public class SubscribeRequest { public string? PlanHandle { get; set; } }
public class SwitchPlanRequest { public string? PlanHandle { get; set; } }
public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}
public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}
public class NextBillingDateRequest { public string? Date { get; set; } }
