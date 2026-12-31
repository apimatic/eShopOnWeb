using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public static class SubscriptionStates
{
    // States after which a customer may sign up for the same plan again. "on_hold" and
    // "suspended" are deliberately absent: those subscriptions can resume, so creating a
    // second one would double bill the customer.
    private static readonly HashSet<string> _ended = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public static bool HasEnded(string state) => _ended.Contains(state);
}
