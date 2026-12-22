using System;

namespace Microsoft.eShopWeb.ApplicationCore.Maxio;

/// <summary>
/// Identity information about the eShopOnWeb user that a Maxio customer should represent.
/// </summary>
public sealed record MaxioCustomerInfo(string Reference, string FirstName, string LastName, string Email)
{
    /// <summary>
    /// Prefix used for all Maxio <c>reference</c> values created by this integration so that
    /// records in the Maxio site can be traced back to eShopOnWeb.
    /// </summary>
    public const string ReferencePrefix = "eshop";
}

/// <summary>
/// A customer record in Maxio (the billing system of record).
/// </summary>
public sealed record MaxioCustomer(
    long Id,
    string? Reference,
    string? Email,
    string? FirstName,
    string? LastName,
    DateTimeOffset? CreatedAt);

/// <summary>
/// A subscribable plan (a product within the configured Maxio product family).
/// </summary>
public sealed record MaxioPlan(
    long Id,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    long? TrialPriceInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequireCreditCard,
    bool Taxable);

/// <summary>
/// Result of enrolling a customer in a plan: the subscription plus whether it was newly
/// created or an already-existing live subscription was returned (idempotent replay).
/// </summary>
public sealed record MaxioSubscriptionEnrollment(MaxioSubscription Subscription, bool AlreadyExisted);

/// <summary>
/// A subscription record in Maxio, projected to the fields the storefront needs.
/// </summary>
public sealed record MaxioSubscription(
    long Id,
    string? Reference,
    string State,
    string? ProductHandle,
    string? ProductName,
    long? ProductPriceInCents,
    int? ProductInterval,
    string? ProductIntervalUnit,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ActivatedAt,
    bool? CancelAtEndOfPeriod,
    long BalanceInCents);