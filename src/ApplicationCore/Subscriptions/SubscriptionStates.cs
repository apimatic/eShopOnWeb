using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public static class SubscriptionStates
{
    // States a subscription does not come back from on its own. Anything else (including
    // past_due, on_hold, suspended and states added later) still counts as subscribed.
    private static readonly HashSet<string> Ended = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public static bool HasEnded(string state) => Ended.Contains(state);
}
