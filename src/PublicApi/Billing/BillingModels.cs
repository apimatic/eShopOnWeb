using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal? Price, int? Interval, string? IntervalUnit, string? Brand);

public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents,
    DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, string? Quantity, DateTimeOffset? RecordedAt, string? Memo);

public record ComponentUsageDto(int? ComponentId, string? Name, string? UnitName, IReadOnlyList<UsageEntryDto> Entries, bool Truncated);

public record DayUsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, int PricePointId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateDto(int SubscriptionId, DateTimeOffset? NextBillingDate);

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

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

public class NextBillingDateRequest
{
    public string? Date { get; set; }
}
