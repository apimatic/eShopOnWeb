namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>Minimal projection of a Maxio Subscription response.</summary>
public sealed record MaxioSubscription(
    long Id,
    string State,
    string? Reference,
    long CustomerId,
    string? PlanHandle,
    string? PlanName,
    int PriceInCents,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt);
