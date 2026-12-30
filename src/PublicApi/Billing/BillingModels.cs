using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A caller-facing refusal: becomes a 4xx (or 5xx for provider faults) with a reason.</summary>
public sealed class BillingException : Exception
{
    public int Status { get; }
    /// <summary>True when the provider may or may not have carried out a write.</summary>
    public bool Unknown { get; }

    public BillingException(int status, string message, bool unknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Unknown = unknown;
    }
}

public record PlanDto(int? Id, string? Handle, string? Name, long? PriceInCents, decimal? Price, int? Interval,
    string? IntervalUnit, string? Brand, IReadOnlyList<CurrencyPriceDto>? CurrencyPrices = null);

public record CurrencyPriceDto(int? Id, string? Currency, decimal? Price, string? FormattedPrice);

public record SubscriptionDto(int? Id, string? State, string? PlanHandle, string? PlanName, bool? Paid,
    long? BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, string? Memo, decimal Quantity);

public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Usages);

public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record AddPlanRequest(string? Name, decimal? Price, string? Brand, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
