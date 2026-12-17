namespace Microsoft.eShopWeb.PublicApi.Services;

public static class MaxioReferences
{
    public static string Customer(string userId) => $"eshop:user:{userId}";

    public static string Subscription(string userId, string planHandle) =>
        $"eshop:sub:{userId}:{planHandle}";
}
