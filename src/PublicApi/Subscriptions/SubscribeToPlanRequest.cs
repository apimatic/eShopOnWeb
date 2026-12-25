namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeToPlanRequest
{
    public string? PlanHandle { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
}
