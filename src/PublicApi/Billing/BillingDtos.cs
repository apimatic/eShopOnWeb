using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents, int? Interval, string? IntervalUnit, string Brand);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool? Paid, long? BalanceInCents, string? NextBillingAt);

public record UsageComponentDto(int ComponentId, string? Name, string? Unit, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, decimal Total, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public class SubscribeBody
{
    public string? Handle { get; set; }
    public string? PlanHandle { get; set; }
}

public class CreatePlanBody
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public JsonElement? Brand { get; set; }
}

public class CurrencyPriceBody
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateBody
{
    public string? Date { get; set; }
}
