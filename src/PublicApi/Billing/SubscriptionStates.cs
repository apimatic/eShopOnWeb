using MaxioAdvancedBilling.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class SubscriptionStates
{
    /// <summary>
    /// True when the subscription is over and the user may subscribe to the plan again. Anything else,
    /// including a state this build does not know, still counts as subscribed.
    /// </summary>
    public static bool IsEnded(string? state)
        => state == SubscriptionState.Canceled.Value
           || state == SubscriptionState.Expired.Value
           || state == SubscriptionState.FailedToCreate.Value
           || state == SubscriptionState.TrialEnded.Value;
}
