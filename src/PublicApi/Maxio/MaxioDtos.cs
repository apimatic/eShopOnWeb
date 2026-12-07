using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure the endpoint answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write whose connection failed after Maxio may have acted.</summary>
public class UnknownOutcomeException : BillingException
{
    public UnknownOutcomeException(Exception inner)
        : base(503, "Maxio did not answer; the outcome of the request is unknown.", inner)
    {
    }
}

public record PlanDto(int PlanId, string Handle, string Name, long PriceInCents, decimal MonthlyPrice,
    string? Currency, int BrandId, string BrandName);

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int SubscriptionId,
    string State,
    bool Paid,
    long BalanceInCents,
    string PlanHandle,
    string PlanName,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt,
    string? Message = null,
    IReadOnlyList<string>? Warnings = null);

public record UsageEntryDto(long? Id, DateTimeOffset? CreatedAt, decimal Quantity, string? Memo);

public record ComponentUsageDto(int ComponentId, string? Name, string? Handle, string? Unit,
    IReadOnlyList<UsageEntryDto> Usages, decimal Total);

public record DailyUsage(int SubscriptionId, DateOnly Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, DateOnly NextBillingDate, string? Message);
