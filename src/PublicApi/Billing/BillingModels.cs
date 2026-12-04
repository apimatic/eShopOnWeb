using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, string? Currency, int? BrandId, string? Brand);

public record PlanListDto(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId,
    string State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    long BalanceInCents,
    string? Currency,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageComponentDto(int? ComponentId, string? Handle, string? Name, string? Unit, decimal Total);

public record UsageDto(string Date, decimal Total, List<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);
