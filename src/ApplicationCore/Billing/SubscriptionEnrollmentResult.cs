namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionEnrollmentResult(
    SubscriptionSummary Subscription,
    bool AlreadyExisted);
