using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A recurring plan offered from the configured Maxio product family.</summary>
public record BillingPlan(
    int? ProductId,
    string Handle,
    string Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);

/// <summary>The plans of the configured family. <see cref="Truncated"/> is true when the page cap was hit.</summary>
public record PlanCatalog(IReadOnlyList<BillingPlan> Plans, bool Truncated);

/// <summary>What this application reads from a Maxio subscription.</summary>
public record BillingSubscription(
    int Id,
    string? Reference,
    int? CustomerId,
    string? ProductHandle,
    string? ProductName,
    string State,
    bool IsLive,
    long? PriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt);

/// <summary>The Maxio site's invoicing architecture, which decides the valid payment collection methods.</summary>
public enum SiteBillingArchitecture
{
    RelationshipInvoicing,
    Statements,
}
