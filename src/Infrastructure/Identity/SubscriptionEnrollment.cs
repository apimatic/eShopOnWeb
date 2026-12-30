namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable claim on an enrollment attempt. Billing data is read from Maxio.
public sealed class SubscriptionEnrollment
{
    public int MaxioSiteId { get; set; }
    public string Reference { get; set; } = string.Empty;
}
