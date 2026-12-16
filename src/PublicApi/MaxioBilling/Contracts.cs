using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public class PlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? ProductFamilyName { get; set; }
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Partial { get; set; }
}

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? State { get; set; }
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public long? CurrentBillingAmountInCents { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? OnHoldAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
    public string? Reference { get; set; }
}

public class CurrencyPriceDto
{
    public int? Id { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? Role { get; set; }
}

public class UsageComponentDto
{
    public int? ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public decimal Quantity { get; set; }
}

public class UsageDayDto
{
    public string Date { get; set; } = string.Empty;
    public decimal TotalQuantity { get; set; }
    public bool Partial { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Plan { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? IdempotencyToken { get; set; }

    public string? ResolvePlanHandle() =>
        FirstNonBlank(PlanHandle, Handle, ProductHandle, Plan);

    internal static string? FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value!.Trim();
            }
        }

        return null;
    }
}

public class SwitchPlanRequest
{
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Plan { get; set; }
    public string? IdempotencyToken { get; set; }

    public string? ResolvePlanHandle() =>
        SubscribeRequest.FirstNonBlank(PlanHandle, Handle, ProductHandle, Plan);
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public long? MonthlyPriceInCents { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? BrandId { get; set; }
    public int? CatalogBrandId { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public string? IdempotencyToken { get; set; }

    public int? ResolveBrandId() => BrandId ?? CatalogBrandId;

    public long? ResolvePriceInCents()
    {
        if (MonthlyPriceInCents.HasValue)
        {
            return MonthlyPriceInCents;
        }

        if (PriceInCents.HasValue)
        {
            return PriceInCents;
        }

        if (MonthlyPrice.HasValue)
        {
            return ToCents(MonthlyPrice.Value, treatIntegerAsCents: false);
        }

        if (Price.HasValue)
        {
            return ToCents(Price.Value, treatIntegerAsCents: true);
        }

        return null;
    }

    internal static long ToCents(decimal value, bool treatIntegerAsCents)
    {
        if (treatIntegerAsCents && value == decimal.Truncate(value))
        {
            return (long)value;
        }

        return (long)Math.Round(value * 100m, MidpointRounding.AwayFromZero);
    }
}

public class CreateCurrencyPriceRequest
{
    [JsonIgnore]
    public int PlanId { get; set; }

    public string? Currency { get; set; }
    public string? CurrencyCode { get; set; }
    public decimal? Price { get; set; }
    public int? PriceInCents { get; set; }
    public string? IdempotencyToken { get; set; }

    public string? ResolveCurrency() =>
        SubscribeRequest.FirstNonBlank(Currency, CurrencyCode);

    public int? ResolvePrice()
    {
        if (PriceInCents.HasValue)
        {
            return PriceInCents;
        }

        if (Price.HasValue)
        {
            return (int)CreatePlanRequest.ToCents(Price.Value, treatIntegerAsCents: true);
        }

        return null;
    }
}

public class SetNextBillingDateRequest
{
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    public string? NextBillingDate { get; set; }
    public string? NextBillingAt { get; set; }
    public string? Date { get; set; }
    public string? BillingDate { get; set; }
    public string? IdempotencyToken { get; set; }

    public string? ResolveDate() =>
        SubscribeRequest.FirstNonBlank(NextBillingDate, NextBillingAt, Date, BillingDate);
}

public class ListPlansRequest
{
}

public class SubscriptionRouteRequest
{
    public SubscriptionRouteRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; }
}

public class UsageRouteRequest
{
    public UsageRouteRequest(int subscriptionId, string? date)
    {
        SubscriptionId = subscriptionId;
        Date = date;
    }

    public int SubscriptionId { get; }
    public string? Date { get; }
}
