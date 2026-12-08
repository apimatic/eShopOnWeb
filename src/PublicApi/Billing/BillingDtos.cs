using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, decimal? MonthlyPrice, string? Brand);

public record PlanListDto(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long? BalanceInCents,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt,
    bool? Paid,
    bool? PaidCheckComplete);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, bool Truncated);

public record UsageDto(int SubscriptionId, string Date, List<UsageComponentDto> Components);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, DateTimeOffset? NextBillingAt);
