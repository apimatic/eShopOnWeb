namespace Microsoft.eShopWeb.Infrastructure.Data;

// A durable reservation is written before a remote subscription is created.
public class SubscriptionEnrollment
{
    public int Id { get; set; }
    public string Site { get; set; } = null!;
    public string Family { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public long? SubscriptionId { get; set; }
}
