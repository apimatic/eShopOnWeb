using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

public sealed record SubscriptionPlanDto
{
    public int? ProductId { get; init; }
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public bool? RequireCreditCard { get; init; }
    public bool? Taxable { get; init; }
}

public sealed record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public sealed record SubscriptionSummaryDto
{
    public int SubscriptionId { get; init; }
    public int CustomerId { get; init; }
    public int? ProductId { get; init; }
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public decimal Price { get; init; }
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? NextAssessmentAt { get; init; }
    public string Reference { get; init; } = string.Empty;
}

public enum BillingFailureKind
{
    InvalidRequest = 0,
    Conflict = 1,
    NotFound = 2,
    ProviderRejected = 3,
    ProviderUnavailable = 4
}

public sealed record BillingFailure(
    BillingFailureKind Kind,
    string Message,
    int? ProviderStatusCode = null,
    IReadOnlyList<string>? Details = null);

public sealed record SubscriptionPlanCatalogResult(
    SubscriptionPlanCatalog? Catalog,
    BillingFailure? Failure);

public sealed record SubscriptionSummaryResult(
    SubscriptionSummaryDto? Subscription,
    BillingFailure? Failure);

public sealed record SubscriptionListResult(
    IReadOnlyList<SubscriptionSummaryDto>? Subscriptions,
    BillingFailure? Failure);
