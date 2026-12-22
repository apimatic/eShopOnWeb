using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A shopper's subscription, projected from a Maxio subscription: the plan,
/// price, state and billing dates surfaced by the eShopOnWeb subscription
/// endpoints.
/// </summary>
/// <param name="Id">The Maxio subscription id.</param>
/// <param name="State">The Maxio subscription state (e.g. active, trialing, past_due, canceled).</param>
/// <param name="CustomerId">The Maxio customer id the subscription belongs to.</param>
/// <param name="Plan">The subscribed plan (product), when the subscription has an associated product.</param>
/// <param name="CurrentPeriodStartedAt">When the current billing period started.</param>
/// <param name="CurrentPeriodEndsAt">When the current billing period ends.</param>
/// <param name="NextAssessmentAt">The next billing (assessment) date.</param>
/// <param name="ActivatedAt">When the subscription was activated.</param>
/// <param name="CreatedAt">When the subscription was created.</param>
/// <param name="CancelAtEndOfPeriod">Whether the subscription is scheduled to cancel at period end.</param>
public record MaxioSubscriptionInfo(
    long Id,
    string? State,
    long? CustomerId,
    MaxioPlanInfo? Plan,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod);