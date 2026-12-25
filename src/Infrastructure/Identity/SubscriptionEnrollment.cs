namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable claim on one user/product enrollment. A row is committed before calling Maxio.
public class SubscriptionEnrollment
{
    public string Id { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}
