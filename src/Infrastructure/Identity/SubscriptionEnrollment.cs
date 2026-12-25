namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable, write-once reservation made before a remote subscription is created.
public class SubscriptionEnrollment
{
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
}
