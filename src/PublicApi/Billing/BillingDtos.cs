using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, int BrandId, string BrandName);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    bool Paid,
    decimal BalanceDue,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, decimal Quantity);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, decimal Total, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);
