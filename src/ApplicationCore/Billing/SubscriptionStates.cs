namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The subscription states this application makes decisions on.
/// </summary>
public static class SubscriptionStates
{
    /// <summary>Transient: still being created, so its dates are not known yet.</summary>
    public const string Pending = "pending";
    public const string Canceled = "canceled";
    public const string Expired = "expired";
    public const string FailedToCreate = "failed_to_create";
    public const string TrialEnded = "trial_ended";
    public const string OnHold = "on_hold";
}
