namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class UserBillingProfile
{
    public string UserReference { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
}

public sealed record SubscriptionEnrollmentResult(SubscriptionInfo Subscription, bool AlreadyExisted);
