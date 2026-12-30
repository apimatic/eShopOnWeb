using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, string? Description, decimal MonthlyPrice, string? Currency, int BrandId, string BrandName);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    decimal? BalanceDue,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt);

public record UsageEntryDto(long? UsageId, DateTimeOffset? RecordedAt, string? Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? ComponentName, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Usages);

public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

// Request bodies. Both the short and the long member names are accepted.
public class SubscribeRequestBody
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Resolve() => string.IsNullOrWhiteSpace(PlanHandle) ? Handle : PlanHandle;
}

public class CreatePlanRequestBody
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public decimal? Price { get; set; }
    public int? BrandId { get; set; }
    public int? CatalogBrandId { get; set; }
    public decimal? ResolvePrice() => MonthlyPrice ?? Price;
    public int? ResolveBrand() => BrandId ?? CatalogBrandId;
}

public class CurrencyPriceRequestBody
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequestBody
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
    public string? Resolve() => string.IsNullOrWhiteSpace(Date) ? NextBillingDate : Date;
}
