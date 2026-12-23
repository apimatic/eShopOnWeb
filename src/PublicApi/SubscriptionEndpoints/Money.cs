namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class Money
{
    /// <summary>Converts minor units to major units, keeping two decimal places (29900 becomes 299.00).</summary>
    public static decimal FromCents(long cents) => decimal.Round(cents / 100m, 2) + 0.00m;
}
