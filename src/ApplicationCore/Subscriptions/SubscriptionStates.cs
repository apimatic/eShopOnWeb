namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public static class SubscriptionStates
{
    public static bool IsEnded(string state) =>
        state is "canceled" or "expired" or "failed_to_create" or "trial_ended";
}
