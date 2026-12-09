using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int ProductId, string Handle, string Name, decimal MonthlyPrice, int BrandId);

/// <summary>Truncated is true when the page cap stopped the walk, so the list may be incomplete.</summary>
public record PlanListDto(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId,
    string State,
    string PlanHandle,
    string PlanName,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, int Records);

public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);
