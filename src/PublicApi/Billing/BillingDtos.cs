using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, long? PriceInCents, decimal? MonthlyPrice, int? Interval, string? IntervalUnit, string? Brand);

public record ListPlansResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    long? BalanceInCents,
    bool? Paid);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? Unit, List<UsageEntryDto> Usages, decimal TotalQuantity, bool Truncated);

public record UsageResponse(int SubscriptionId, string Date, List<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(string? Currency, double? Price, string? FormattedPrice, string? Role);

public record PlanCurrencyPricesResponse(int PlanId, List<CurrencyPriceDto> CurrencyPrices);

public record NextBillingDateResponse(int SubscriptionId, string NextBillingDate);

public class PlanHandleRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public decimal? Price { get; set; }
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
