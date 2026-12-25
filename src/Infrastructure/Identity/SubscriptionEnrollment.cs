namespace Microsoft.eShopWeb.Infrastructure.Identity;

// An append-only write reservation, not a copy of a Maxio subscription.
public sealed class SubscriptionEnrollment
{
    public string Id { get; init; } = null!;
}
