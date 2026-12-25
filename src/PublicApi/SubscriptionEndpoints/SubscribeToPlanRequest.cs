namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeToPlanRequest
{
    public required string ProductHandle { get; init; }
}
