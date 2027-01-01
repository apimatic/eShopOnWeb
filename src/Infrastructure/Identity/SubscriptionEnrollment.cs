namespace Microsoft.eShopWeb.Infrastructure.Identity;

// This record is an enrollment claim, not a copy of the billing state.
public class SubscriptionEnrollment
{
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
}
