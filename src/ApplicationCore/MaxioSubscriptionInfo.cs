using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore;

/// <summary>
/// A subscribable plan (Maxio product) inside the configured product family.
/// </summary>
public record MaxioPlanInfo
{
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public long? PriceInCents { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public long? TrialPriceInCents { get; init; }
    public long? InitialChargeInCents { get; init; }
    public bool? RequireCreditCard { get; init; }
    public bool? Taxable { get; init; }
}

/// <summary>
/// An add-on component (e.g. a metered component) inside the configured product family.
/// </summary>
public record MaxioComponentInfo
{
    public string? Handle { get; init; }
    public string? Name { get; init; }
    public string? Kind { get; init; }
    public long? PricePerUnitInCents { get; init; }
    public string? UnitName { get; init; }
}

/// <summary>
/// Everything <c>GET /api/subscription-plans</c> needs: the configured family plus its
/// plans and components, resolved fresh from Maxio on every call (numeric ids are never
/// persisted — they are reassigned on re-seed).
/// </summary>
public record MaxioPlansInfo
{
    public string? ProductFamilyHandle { get; init; }
    public string? ProductFamilyName { get; init; }
    public IReadOnlyList<MaxioPlanInfo> Plans { get; init; } = Array.Empty<MaxioPlanInfo>();
    public IReadOnlyList<MaxioComponentInfo> Components { get; init; } = Array.Empty<MaxioComponentInfo>();
}

/// <summary>
/// A caller-selected add-on for <see cref="IMaxioSubscriptionService.SubscribeAsync"/>:
/// the component handle (validated against the family's component list) and an optional
/// quantity.
/// </summary>
public record MaxioComponentSelection
{
    public string Handle { get; init; } = string.Empty;
    public int? Quantity { get; init; }
}

/// <summary>
/// A subscription as Maxio holds it — the billing system of record's view of one
/// enrollment. <see cref="NextBillingAt"/> is the subscription's current-period end
/// ("when the next regularly scheduled attempted charge will occur"); the generated
/// subscription model declares no separate next-billing field.
/// </summary>
public record MaxioSubscriptionInfo
{
    public int? Id { get; init; }
    public string? State { get; init; }
    public string? Reference { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long? PriceInCents { get; init; }
    public string? Currency { get; init; }
    public DateTimeOffset? NextBillingAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
}