namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    /// <summary>Billing provider's numeric id. Not stable across catalog re-seeds; use the handle.</summary>
    public int? ProductId { get; init; }

    /// <summary>Send this as productHandle to subscribe.</summary>
    public string ProductHandle { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long? PriceInCents { get; init; }
    public decimal? Price { get; init; }

    /// <summary>Billed every <see cref="Interval"/> <see cref="IntervalUnit"/>s.</summary>
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
}
