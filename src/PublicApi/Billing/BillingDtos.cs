using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, decimal Price, int? Interval, string? IntervalUnit, string? Brand, int? BrandId);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId, string? State, int? PlanId, string? PlanHandle, string? PlanName,
    long BalanceInCents, bool Paid, string? NextBillingDate, bool CancelAtEndOfPeriod);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity);

public record UsageResponse(string Date, int SubscriptionId, IReadOnlyList<UsageComponentDto> Components, decimal Total, bool Truncated);

public record CreatedPlanDto(int PlanId, string? Handle, string? Name, decimal Price, string? Brand, int BrandId);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public class SubscribeRequest
{
    public string? Plan { get; set; }
    public string? PlanHandle { get; set; }
    public string? Handle => string.IsNullOrWhiteSpace(Plan) ? PlanHandle : Plan;
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
    public string? Description { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
    public string? Value => string.IsNullOrWhiteSpace(Date) ? NextBillingDate : Date;
}
