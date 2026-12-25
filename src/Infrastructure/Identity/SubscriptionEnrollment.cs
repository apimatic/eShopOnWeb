namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A reservation is committed before the external create call. It is never automatically
// removed after an uncertain outcome: Maxio does not specify an idempotent create operation.
public class SubscriptionEnrollment
{
    public string Id { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string PlanHandle { get; set; } = null!;
    public System.DateTimeOffset CreatedAt { get; set; }
}
