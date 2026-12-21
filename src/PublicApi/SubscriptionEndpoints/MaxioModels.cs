using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Read model for a Maxio product, restricted to fields from the OpenAPI schema.</summary>
public sealed record MaxioCatalogProduct(
    int Id,
    string Handle,
    string? Name,
    string? Description,
    int PriceInCents,
    int Interval,
    string IntervalUnit,
    int? InitialChargeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequiresPaymentMethod,
    string? ProductFamilyHandle,
    DateTimeOffset? ArchivedAt);

/// <summary>Read model for a Maxio customer.</summary>
public sealed record MaxioCustomer(int Id, string Email, string Reference);

/// <summary>Read model for a Maxio subscription.</summary>
public sealed record MaxioBillingSubscription(
    int Id,
    string State,
    string? Reference,
    int PriceInCents,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? CreatedAt,
    string? ProductHandle,
    string? ProductName,
    int? ProductInterval,
    string? ProductIntervalUnit,
    int? CustomerId);
