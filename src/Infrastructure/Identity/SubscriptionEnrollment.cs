namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable reservation is created before the non-idempotent remote operation.
public class SubscriptionEnrollment
{
    public string Id { get; set; } = null!;
    public bool Rejected { get; set; }
}
