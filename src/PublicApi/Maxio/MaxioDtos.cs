using System;
using System.Globalization;
using System.Text;
using MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class PlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? ProductFamilyId { get; set; }
    public string? Brand { get; set; }
}

public sealed class SubscriptionDto
{
    public int? Id { get; set; }
    public string? State { get; set; }
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
    public int? CustomerId { get; set; }
    public string? Reference { get; set; }
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? ScheduledCancellationAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? OnHoldAt { get; set; }
    public DateTimeOffset? AutomaticallyResumeAt { get; set; }
}

public static class MaxioDtos
{
    public static PlanDto ToPlan(Product product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents is null ? null : product.PriceInCents.Value / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit?.Value,
        ProductFamilyId = product.ProductFamily?.Id,
        Brand = product.ProductFamily?.Name
    };

    public static SubscriptionDto ToSubscription(Subscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State?.Value,
        Paid = (subscription.BalanceInCents ?? 0) <= 0,
        BalanceInCents = subscription.BalanceInCents,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        CustomerId = subscription.Customer?.Id,
        Reference = subscription.Reference,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
        ScheduledCancellationAt = subscription.ScheduledCancellationAt,
        CanceledAt = subscription.CanceledAt,
        OnHoldAt = subscription.OnHoldAt,
        AutomaticallyResumeAt = subscription.AutomaticallyResumeAt
    };
}

public static class MaxioText
{
    public static string Slug(string value)
    {
        var builder = new StringBuilder();
        var lastWasDash = false;

        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                lastWasDash = false;
            }
            else if (!lastWasDash && builder.Length > 0)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length == 0)
        {
            slug = "plan";
        }

        return slug.Length <= 40 ? slug : slug[..40].TrimEnd('-');
    }

    public static bool TryParseBillingDate(string? value, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dateOnly))
        {
            result = new DateTimeOffset(dateOnly.Year, dateOnly.Month, dateOnly.Day, 12, 0, 0, TimeSpan.Zero);
            return true;
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dateTime))
        {
            result = dateTime;
            return true;
        }

        return false;
    }

    public static bool TryParseDay(string? value, out DateOnly result)
    {
        result = default;
        return !string.IsNullOrWhiteSpace(value)
            && DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out result);
    }

    public static long ToCents(decimal amount)
    {
        return (long)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);
    }
}
