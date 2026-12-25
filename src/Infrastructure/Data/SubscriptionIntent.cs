namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A durable claim on one enrollment. Once persisted, a remote create is never
/// automatically repeated, even when its result is unknown.
/// </summary>
public class SubscriptionIntent
{
    public string Id { get; set; } = null!;
    public string HandleKey { get; set; } = null!;
    public long SiteId { get; set; }
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public long? SubscriptionId { get; set; }
}
