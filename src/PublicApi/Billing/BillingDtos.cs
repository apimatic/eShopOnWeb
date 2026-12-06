using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit, string? Brand);
public record PlansResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, string PaidBasis, long? BalanceInCents,
    DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, string? Note = null);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, string Quantity, string? Memo);
public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Total, List<UsageEntryDto> Entries, bool Truncated);
public record UsageForDayResponse(int SubscriptionId, string Date, List<UsageComponentDto> Components, bool Truncated);

public record NextBillingDateDto(int SubscriptionId, string? State, string RequestedDate, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
public record CurrencyPriceDto(int PlanId, int PricePointId, string Currency, double Price);

public class SubscribeBody { public string? PlanHandle { get; set; } }
public class SwitchBody { public string? PlanHandle { get; set; } }
public class CreatePlanBody
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public string? Brand { get; set; }
    public int? CatalogBrandId { get; set; }
    public string? Description { get; set; }
}
public class CurrencyPriceBody { public string? Currency { get; set; } public decimal? Price { get; set; } }
public class NextBillingDateBody { public string? Date { get; set; } }
