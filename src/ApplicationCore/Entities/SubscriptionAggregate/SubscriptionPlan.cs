using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A recurring plan offered by the billing system of record.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>
/// The plans currently on offer, all from one product family.
/// </summary>
/// <param name="ProductFamilyHandle">The configured family the plans belong to.</param>
/// <param name="Plans">The plans that can be subscribed to.</param>
/// <param name="IsTruncated">True when the billing system holds more plans than were read.</param>
public record SubscriptionPlanCatalog(
    string ProductFamilyHandle,
    IReadOnlyList<SubscriptionPlan> Plans,
    bool IsTruncated);
