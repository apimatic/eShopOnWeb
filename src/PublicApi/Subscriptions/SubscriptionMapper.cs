using System;
using System.Globalization;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionMapper
{
    private static readonly string[] TerminalStates =
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public static SubscriptionPlanDto ToPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? product.Handle ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = FormatPrice(product.PriceInCents),
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        PricePointName = product.ProductPricePointName,
        RequiresPaymentMethod = product.RequireCreditCard
    };

    public static SubscriptionDto ToSubscription(MaxioSubscription subscription)
    {
        var priceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0;
        var state = subscription.State ?? string.Empty;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            CustomerId = subscription.Customer?.Id,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = priceInCents,
            Price = FormatPrice(priceInCents),
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
            State = state,
            IsActive = !IsTerminal(state),
            NextBillingDate = ParseDate(subscription.CurrentPeriodEndsAt),
            CreatedAt = ParseDate(subscription.CreatedAt)
        };
    }

    public static bool IsTerminal(string? state) =>
        !string.IsNullOrWhiteSpace(state) &&
        Array.IndexOf(TerminalStates, state.ToLowerInvariant()) >= 0;

    public static string FormatPrice(long cents) =>
        (cents / 100m).ToString("F2", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }
}

/// <summary>
/// Builds a stable per-attempt idempotency key. The minute bucket makes simultaneous
/// submissions share a token while allowing a later resubscribe after cancellation.
/// Maxio rejects a repeated <c>uniqueness_token</c> within 60 minutes with HTTP 409;
/// the service then reconciles by reading the subscription back instead of creating a second one.
/// </summary>
public static class SubscriptionIdempotency
{
    public static string CreateToken(string material)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return new Guid(hash.AsSpan(0, 16)).ToString("D", CultureInfo.InvariantCulture);
    }

    public static string AttemptBucket(DateTimeOffset utcNow) =>
        utcNow.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
}
