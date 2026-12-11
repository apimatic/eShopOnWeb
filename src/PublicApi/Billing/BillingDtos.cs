using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int PlanId, string Handle, string Name, long PriceInCents, decimal MonthlyPrice,
    int? Interval, string? IntervalUnit, string Brand, int BrandId);

public record PlanListDto(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int SubscriptionId, string State, string? PlanHandle, string? PlanName, long? PlanPriceInCents,
    long BalanceInCents, bool Paid, bool PaidCheckComplete, string? NextPlanHandle,
    System.DateTimeOffset? CurrentPeriodEndsAt, System.DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity);

public record UsageDto(int SubscriptionId, string Date, decimal Total, List<UsageComponentDto> Components,
    bool Truncated, List<int> TruncatedComponentIds);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, string State);

public record SubscribeRequestBody(string? PlanHandle);
public record SwitchRequestBody(string? PlanHandle);
public record CreatePlanRequestBody(string? Name, decimal? MonthlyPrice, string? Brand, int? CatalogBrandId, string? Handle);
public record CurrencyPriceRequestBody(string? Currency, decimal? Price);
public record NextBillingDateRequestBody(System.DateOnly? Date);
