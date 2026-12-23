using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Classifies billing-system subscription states.
/// </summary>
/// <remarks>
/// The billing system may introduce new states at any time, so the classification is deliberately
/// expressed as "everything that is not known to be over is live". Treating an unknown state as
/// live errs on the side of NOT creating a second subscription.
/// </remarks>
public static class SubscriptionStates
{
    public const string Active = "active";
    public const string Canceled = "canceled";
    public const string Expired = "expired";
    public const string TrialEnded = "trial_ended";
    public const string FailedToCreate = "failed_to_create";

    private static readonly HashSet<string> _endOfLife = new(StringComparer.OrdinalIgnoreCase)
    {
        Canceled,
        Expired,
        TrialEnded,
        FailedToCreate
    };

    /// <summary>Transient state of a subscription the billing system is still creating.</summary>
    public const string Pending = "pending";

    public static bool IsEndOfLife(string? state) => state is not null && _endOfLife.Contains(state);

    /// <summary>
    /// True while the billing system is still creating the subscription: its final state and
    /// billing dates are not known yet.
    /// </summary>
    public static bool IsBeingCreated(string? state) => string.Equals(state, Pending, StringComparison.OrdinalIgnoreCase);

    public static bool IsLive(string? state) => !IsEndOfLife(state);
}
