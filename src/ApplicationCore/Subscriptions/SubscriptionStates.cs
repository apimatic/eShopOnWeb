using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public static class SubscriptionStates
{
    private static readonly HashSet<string> Ended = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled", "expired", "failed_to_create", "trial_ended"
    };

    public static bool IsEnded(string state) => Ended.Contains(state);

    /// <summary>Still being created: the billing system has not finished, so details may be missing.</summary>
    public static bool IsPending(string state) => string.Equals(state, "pending", StringComparison.OrdinalIgnoreCase);
}
