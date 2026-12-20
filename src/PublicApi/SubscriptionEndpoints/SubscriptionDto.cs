namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public int PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public long MaxioCustomerId { get; set; }
    public long MaxioSubscriptionId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public static SubscriptionDto FromModel(ApplicationCore.Models.SubscriptionView view) => new()
    {
        PlanHandle = view.PlanHandle,
        PlanName = view.PlanName,
        PriceInCents = view.PriceInCents,
        State = view.State,
        NextBillingAt = view.NextBillingAt,
        MaxioCustomerId = view.MaxioCustomerId,
        MaxioSubscriptionId = view.MaxioSubscriptionId,
        Reference = view.Reference,
        CreatedAtUtc = view.CreatedAtUtc,
        UpdatedAtUtc = view.UpdatedAtUtc
    };
}
