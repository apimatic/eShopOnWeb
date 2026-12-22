using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A customer's enrollment in a subscription plan, as held by the billing system of record.
/// </summary>
/// <param name="Id">Maxio subscription id.</param>
/// <param name="State">Subscription state wire value (e.g. "active", "past_due", "canceled").</param>
/// <param name="NextBillingAt">End of the current recurring period — when the next regularly scheduled charge is attempted.</param>
/// <param name="PriceInCents">Recurring amount of the subscribed product, in cents.</param>
/// <param name="Reference">Application-supplied reference of the subscription in the billing system.</param>
/// <param name="PlanHandle">Handle of the subscribed plan.</param>
/// <param name="PlanName">Name of the subscribed plan.</param>
/// <param name="CustomerId">Billing-system customer id.</param>
public sealed record Subscription(
    int? Id,
    string? State,
    DateTimeOffset? NextBillingAt,
    long? PriceInCents,
    string? Reference,
    string? PlanHandle,
    string? PlanName,
    int? CustomerId);