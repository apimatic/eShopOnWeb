namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public record SubscriberProfile
{
    public string UserName { get; init; } = string.Empty;

    public string Email { get; init; } = string.Empty;

    public string FirstName { get; init; } = string.Empty;

    public string LastName { get; init; } = string.Empty;
}
