using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A failure the endpoint reports as an HTTP status with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have reached Maxio and its outcome could not be settled.</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, decimal MonthlyPrice, int? Interval, string? IntervalUnit, int BrandId, string BrandName);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id,
    string? PlanHandle,
    string? PlanName,
    string? State,
    bool Paid,
    long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, IReadOnlyList<UsageEntryDto> Usages, decimal TotalQuantity, bool Truncated);

public record DailyUsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
