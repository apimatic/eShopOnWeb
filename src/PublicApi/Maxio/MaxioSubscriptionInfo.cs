using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// An SDK-agnostic view of one subscription, as returned by <see cref="ISubscriptionService"/>.
/// <see cref="NextBillingDate"/> is the provider's <c>current_period_ends_at</c>: the
/// <c>Subscription</c> response model has no <c>next_billing_at</c> field, and the current
/// period end is the next date the subscription bills (decision recorded in
/// maxio-advanced-billing-plan.md §6).
/// </summary>
/// <param name="Id">Maxio subscription id.</param>
/// <param name="PlanHandle">Handle of the subscribed plan (product).</param>
/// <param name="PlanName">Display name of the subscribed plan.</param>
/// <param name="State">Subscription state wire value (e.g. "active"); null when the provider omitted it.</param>
/// <param name="PriceInCents">Subscribed plan price in cents.</param>
/// <param name="Currency">Currency code.</param>
/// <param name="NextBillingDate">When the current billing period ends (next billing date).</param>
/// <param name="Reference">The app-supplied subscription reference.</param>
/// <param name="CreatedAt">Subscription creation timestamp.</param>
public record MaxioSubscriptionInfo(
    int? Id,
    string? PlanHandle,
    string? PlanName,
    string? State,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? NextBillingDate,
    string? Reference,
    DateTimeOffset? CreatedAt);