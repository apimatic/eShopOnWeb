using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Marker request for endpoints that carry no input.
/// </summary>
public sealed class NoRequest
{
    public static readonly NoRequest Value = new();

    private NoRequest()
    {
    }
}

public sealed class BillingErrorResponse
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public sealed class PlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }
    public int? ProductFamilyId { get; set; }
    public bool? RequireCreditCard { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

public sealed class SubscriptionDto
{
    public int? Id { get; set; }
    public string? State { get; set; }
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public int? ProductId { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
    public int? CustomerId { get; set; }
    public string? Currency { get; set; }
    public string? PaymentCollectionMethod { get; set; }
}

public sealed class UsageDayDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
}

public sealed class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public bool Truncated { get; set; }
}

public sealed class CurrencyPriceDto
{
    public int? Id { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public int? PriceInCents { get; set; }
    public string? Role { get; set; }
    public int? ProductPricePointId { get; set; }
}

public sealed class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }

    public string? ResolvePlanHandle() => RequestValues.FirstNonEmpty(PlanHandle, Handle, Plan);
}

public sealed class SwitchPlanRequest
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }

    public string? ResolvePlanHandle() => RequestValues.FirstNonEmpty(PlanHandle, Handle, Plan);
}

public sealed class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public long? PriceInCents { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

public sealed class CreateCurrencyPriceRequest
{
    public int PlanId { get; set; }
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
    public int? PriceInCents { get; set; }
    public int? AmountInCents { get; set; }
}

public sealed class SetNextBillingDateRequest
{
    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
    public string? NextBillingAt { get; set; }

    public string? ResolveDate() => RequestValues.FirstNonEmpty(Date, NextBillingDate, NextBillingAt);
}

public sealed class SubscriptionIdRequest
{
    public int SubscriptionId { get; set; }
}

public sealed class UsageRequest
{
    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
}

internal static class RequestValues
{
    public static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
