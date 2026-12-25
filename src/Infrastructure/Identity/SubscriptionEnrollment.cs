namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable reservation is written before the remote create request is sent.
public class SubscriptionEnrollment
{
    public string Key { get; set; } = null!;
    public string Reference { get; set; } = null!;
}
