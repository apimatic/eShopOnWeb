using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, string Brand, decimal Price, long PriceInCents, int? Interval, string? IntervalUnit);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    decimal BalanceDue,
    long BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, string? Quantity, string? Memo);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries, bool Truncated);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, int Price);

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
    public int? BrandId { get; set; }
    public string? Description { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}
