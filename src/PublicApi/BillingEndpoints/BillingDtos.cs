using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, decimal Price, long PriceInCents,
    int? Interval, string? IntervalUnit, string? Brand, string? BrandHandle);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? State, bool Paid, long BalanceInCents, string? PlanHandle, string? PlanName,
    int? PlanId, string? PaymentCollectionMethod, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt, DateTimeOffset? CreatedAt);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Usages);

public record DailyUsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(string? Currency, double? Price, string? Role);

public record PlanCurrencyPricesResponse(int PlanId, IReadOnlyList<CurrencyPriceDto> CurrencyPrices);

public record NextBillingResponse(int SubscriptionId, string RequestedDate, DateTimeOffset? NextBillingAt);

// ---- requests ----
public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Resolved => !string.IsNullOrWhiteSpace(PlanHandle) ? PlanHandle : Handle;
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public string? Brand { get; set; }
    public int? BrandId { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
    public decimal? TrialPrice { get; set; }
    public decimal? InitialPrice { get; set; }
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
    public string? Resolved => !string.IsNullOrWhiteSpace(Date) ? Date : NextBillingDate;
}
