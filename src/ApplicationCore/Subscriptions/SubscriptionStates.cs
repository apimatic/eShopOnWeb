using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public static class SubscriptionStates
{
    // Deliberately a list of the ended states rather than the live ones: a problem state (past_due, unpaid,
    // on_hold, ...) or one we do not know about must still block a second subscription to the same plan.
    private static readonly HashSet<string> Ended = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public static bool IsEnded(string state) => Ended.Contains(state);
}
