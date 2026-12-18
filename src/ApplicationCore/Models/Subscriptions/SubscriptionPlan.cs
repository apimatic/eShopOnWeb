using System.Globalization;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

public sealed record SubscriptionPlan
{
    public long ProductId { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public bool RequiresCreditCard { get; init; }
    public bool Taxable { get; init; }
    public long? DefaultPricePointId { get; init; }
    public string? DefaultPricePointHandle { get; init; }

    public string FormattedPrice
    {
        get
        {
            var amount = Price.ToString("0.00", CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(Currency))
            {
                return amount;
            }

            if (string.Equals(Currency, "USD", System.StringComparison.OrdinalIgnoreCase))
            {
                return "$" + amount;
            }

            return $"{amount} {Currency!.ToUpperInvariant()}";
        }
    }
}
