namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable at-most-once reservation, created before sending a signup to Maxio.
public class SubscriptionReservation
{
    public string Id { get; set; } = null!;
}
