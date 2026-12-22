using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Classifies Maxio subscription states (see the Billing API "Subscription States" reference).
/// eShopOnWeb uses this to decide whether an existing subscription for a plan is "current"
/// (the user is subscribed — return it instead of creating a duplicate) or end-of-life (the
/// user may start a fresh subscription for the same plan).
/// </summary>
public static class MaxioSubscriptionStates
{
    /// <summary>
    /// End-of-life states: canceled, expired, failed_to_create, suspended, trial_ended and on_hold.
    /// A customer in one of these states is not actively consuming the plan, so a new subscription
    /// may be created for them.
    /// </summary>
    private static readonly HashSet<string> EndOfLifeStates = new(System.StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "suspended",
        "trial_ended",
        "on_hold",
    };

    /// <summary>
    /// True when the subscription is current for its customer/product — active, trialing, in a
    /// transient processing state (pending/assessing/paused), or in a problem state such as
    /// past_due or unpaid. Unknown and null states are treated as current so that eShopOnWeb
    /// never creates a duplicate subscription based on an unrecognized state.
    /// </summary>
    public static bool IsCurrent(string? state)
        => state is null || !EndOfLifeStates.Contains(state);

    /// <summary>True when the subscription is in an end-of-life state.</summary>
    public static bool IsEndOfLife(string? state)
        => state is not null && EndOfLifeStates.Contains(state);
}