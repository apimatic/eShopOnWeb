namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The subscription states this app makes decisions on. Others are passed through untouched.
/// </summary>
public static class SubscriptionStates
{
    /// <summary>Transient: the subscription is still being created.</summary>
    public const string Pending = "pending";
    public const string Canceled = "canceled";
    public const string Expired = "expired";
    public const string FailedToCreate = "failed_to_create";
    public const string TrialEnded = "trial_ended";
    public const string OnHold = "on_hold";

    public static bool IsEnded(string state) =>
        state is Canceled or Expired or FailedToCreate or TrialEnded;
}
