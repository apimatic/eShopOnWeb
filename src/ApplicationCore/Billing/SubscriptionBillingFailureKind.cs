namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum SubscriptionBillingFailureKind
{
    InvalidRequest = 0,
    PlanNotAvailable = 1,
    Conflict = 2,
    InProgress = 3,
    ProviderRejected = 4,
    ProviderUnavailable = 5,
    OutcomeUnknown = 6
}
