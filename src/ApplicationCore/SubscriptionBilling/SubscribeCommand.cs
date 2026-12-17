namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class SubscribeCommand
{
    public string UserName { get; init; } = string.Empty;
    public string PlanHandle { get; init; } = string.Empty;
    public string? PricePointHandle { get; init; }
    public int? PricePointId { get; init; }
    public string? IdempotencyKey { get; init; }
}
