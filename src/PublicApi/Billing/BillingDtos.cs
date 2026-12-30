using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(long? PlanId, string? Handle, string? Name, string? Description, decimal MonthlyPrice, string? Brand, int? Interval, string? IntervalUnit);

public record PlanListResult(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto
{
    public int SubscriptionId { get; init; }
    public string? State { get; init; }
    public long? PlanId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? BalanceInCents { get; init; }
    public string? CurrentPeriodEndsAt { get; init; }
    public string? CanceledAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Paid { get; init; }
}

public record UsageComponentDto(int? ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity);

public record UsageResult(int SubscriptionId, string Date, List<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceResult(long PlanId, string Currency, decimal Price, string? Role);
