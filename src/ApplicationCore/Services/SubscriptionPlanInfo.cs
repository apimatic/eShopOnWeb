using System;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// A subscription plan (product) offered under the configured Maxio product family.
/// Prices are in cents; <see cref="IntervalUnit"/> is the raw wire value ("day"/"month"/…).
/// </summary>
public sealed record SubscriptionPlanInfo(
    int? Id,
    string? Name,
    string? Handle,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    long? InitialChargeInCents,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool? RequireCreditCard,
    bool? Taxable);