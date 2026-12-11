using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int? PlanId, string? Handle, string? Name, string? Description, decimal? Price, int? Interval, string? IntervalUnit, string? Brand, int? CatalogBrandId);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, bool PaidCheckComplete,
    decimal BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, string? PaymentCollectionMethod);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? Unit, decimal Total, IReadOnlyList<UsageEntryDto> Usages);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int? Id, string? Currency, double? Price, string? FormattedPrice);

public record CurrencyPriceResponse(int PlanId, IReadOnlyList<CurrencyPriceDto> CurrencyPrices);

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public int? CatalogBrandId { get; set; }
    public string? Brand { get; set; }
    public string? Description { get; set; }
}

public class CreateCurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? NextBillingDate { get; set; }
    public string? Date { get; set; }
}
