using System;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// A confirmed subscription of an eShopOnWeb user, as reported back by the Subscribe and
/// My-subscriptions flows. <see cref="State"/> carries the provider's wire value (e.g. "active",
/// "pending"); <see cref="NextBillingAt"/> is the provider's current-period end — when the next
/// regularly scheduled attempted charge will occur; <see cref="NextAssessmentAt"/> diverges from it
/// when a renewal payment fails and is being retried.
/// </summary>
public record UserSubscriptionInfo(
    int? MaxioSubscriptionId,
    string? Reference,
    string PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt);