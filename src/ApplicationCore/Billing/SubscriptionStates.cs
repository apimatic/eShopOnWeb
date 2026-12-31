namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The subscription states this application makes decisions on. The billing system has more;
/// those are passed through to callers untouched.
/// </summary>
public static class SubscriptionStates
{
    public const string Pending = "pending";
    public const string Canceled = "canceled";
    public const string Expired = "expired";
    public const string FailedToCreate = "failed_to_create";
    public const string TrialEnded = "trial_ended";
}
