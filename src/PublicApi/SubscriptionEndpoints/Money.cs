namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class Money
{
    public static decimal FromCents(long cents) => cents / 100m;

    public static decimal? FromCents(long? cents) => cents is { } value ? FromCents(value) : null;
}
