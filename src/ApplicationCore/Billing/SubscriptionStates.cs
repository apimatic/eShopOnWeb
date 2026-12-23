using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Subscription lifecycle states published by the billing provider, and the one
/// classification this application bases decisions on.
/// </summary>
public static class SubscriptionStates
{
    public const string Active = "active";
    public const string Canceled = "canceled";
    public const string Expired = "expired";
    public const string FailedToCreate = "failed_to_create";
    public const string TrialEnded = "trial_ended";

    // States from which a subscription never bills again by itself. Everything else -
    // live states, the dunning ("problem") states, and the pausable on_hold / suspended
    // states that are expected to resume - still occupies the shopper's slot for the
    // plan, so a repeated subscribe must return it instead of opening a second one.
    private static readonly HashSet<string> _ended = new(StringComparer.OrdinalIgnoreCase)
    {
        Canceled,
        Expired,
        FailedToCreate,
        TrialEnded
    };

    public static bool IsEnded(string? state) => state is not null && _ended.Contains(state);
}
