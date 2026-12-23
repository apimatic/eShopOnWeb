using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Classification of subscription lifecycle states. States are kept as the raw strings reported by the
/// billing system so a state introduced there later is passed through rather than rejected.
/// </summary>
public static class SubscriptionStates
{
    public const string Active = "active";
    public const string Trialing = "trialing";
    public const string PastDue = "past_due";
    public const string Canceled = "canceled";
    public const string Expired = "expired";
    public const string FailedToCreate = "failed_to_create";
    public const string TrialEnded = "trial_ended";

    /// <summary>
    /// Terminal states: the enrolment is over and the shopper may subscribe to the same plan again.
    /// Everything else - including problem states such as <c>past_due</c>, <c>unpaid</c> or <c>on_hold</c>, and any
    /// state this build does not know - still occupies the plan, so a repeated subscribe request must not
    /// create a second subscription next to it.
    /// </summary>
    private static readonly HashSet<string> EndedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        Canceled,
        Expired,
        FailedToCreate,
        TrialEnded
    };

    public static bool IsEnded(string? state) => state is not null && EndedStates.Contains(state);
}
