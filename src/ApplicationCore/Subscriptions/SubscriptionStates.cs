using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Classifies billing-provider subscription states for the one decision eShopOnWeb makes on them:
/// may this shopper be enrolled in the plan again?
/// </summary>
public static class SubscriptionStates
{
    // States from which a subscription never bills again. Everything else - including problem states
    // (past_due, unpaid), resumable ones (on_hold, suspended) and any state added by the provider in
    // the future - still occupies the plan, so a second signup would double-bill the shopper.
    private static readonly HashSet<string> _endedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    public static bool HasEnded(string? state)
    {
        return state is not null && _endedStates.Contains(state);
    }
}
