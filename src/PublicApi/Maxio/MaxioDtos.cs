using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record BrandDto(string Handle, string? Name, int? CatalogBrandId);

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, decimal? MonthlyPrice,
    int? Interval, string? IntervalUnit, BrandDto? Brand);

public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string? PlanHandle, string? PlanName, string State, bool Paid, long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Usages, bool Truncated);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

public record CurrencyPriceDto(int PlanId, int PricePointId, string Currency, decimal Price);

public class SubscribeRequest : BaseRequest { public string? PlanHandle { get; set; } }
public class SwitchPlanRequest : BaseRequest { public string? PlanHandle { get; set; } }
public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? BrandId { get; set; }
}
public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}
public class NextBillingDateRequest : BaseRequest { public string? Date { get; set; } }
