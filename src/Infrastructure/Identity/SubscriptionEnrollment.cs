namespace Microsoft.eShopWeb.Infrastructure.Identity;

// This is a write guard, not a copy of the subscription. Maxio owns billing state.
public sealed class SubscriptionEnrollment
{
    public string Key { get; set; } = null!;
}
