namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A committed reservation is the single writer for a user and plan, across API instances.
public class SubscriptionEnrollment
{
    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public bool Rejected { get; set; }
}
