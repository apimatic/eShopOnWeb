using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal Price, int Interval, string IntervalUnit, string Brand);

public record PlanListResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long BalanceInCents,
    System.DateTimeOffset? CurrentPeriodEndsAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? Unit, decimal Total);

public record UsageDto(string Date, decimal Total, bool Complete, List<UsageComponentDto> Components);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateRequest(string? Date);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);
