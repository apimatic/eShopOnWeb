namespace Microsoft.eShopWeb.Infrastructure.Identity;

// One claim per user and plan. It is recorded before calling the billing service.
public class SubscriptionEnrollment
{
    public string Id { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
}
