using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record BrandDto(int? CatalogBrandId, string? Handle, string? Name);

public record PlanDto(int? Id, string? Handle, string? Name, long? PriceInCents, decimal? MonthlyPrice, BrandDto? Brand);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int? Id,
    string? State,
    string? PlanHandle,
    string? PlanName,
    long? BalanceInCents,
    bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? CatalogBrandId);

public record CurrencyPriceRequest(string? Currency, decimal? Price);

public record NextBillingDateRequest(string? Date);

public record CurrencyPriceDto(int? PlanId, string? Currency, decimal? Price, string? FormattedPrice);

public record UsageEntryDto(int? ComponentId, string? ComponentName, decimal Quantity, int Records);

public record UsageDayResponse(int SubscriptionId, string Date, IReadOnlyList<UsageEntryDto> Components, bool Truncated);

public record NextBillingDateResponse(int SubscriptionId, DateTimeOffset? NextBillingAt, string? State);

/// <summary>A refusal the endpoint answers with <see cref="Status"/> and the message as the reason.</summary>
public class BillingException : Exception
{
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public int Status { get; }
}
