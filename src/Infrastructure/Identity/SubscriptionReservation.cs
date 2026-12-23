namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable claim, written before the external subscription request is sent.
public class SubscriptionReservation
{
    public string Key { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
}
