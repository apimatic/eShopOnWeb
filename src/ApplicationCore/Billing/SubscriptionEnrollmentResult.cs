namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class SubscriptionEnrollmentResult
{
    public BillingCustomer Customer { get; init; } = new();
    public BillingSubscription Subscription { get; init; } = new();
    public bool Created { get; init; }
}
