namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionAuthentication
{
    // Only tokens signed by PublicApi's signing key can access billing.
    public const string Scheme = "SubscriptionBearer";
}
