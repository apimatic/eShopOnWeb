using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record BillingSubscription(
    int Id,
    string? Reference,
    string State,
    string ProductHandle,
    string ProductName,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? CurrentPeriodStartedAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? CanceledAt,
    string? PaymentCollectionMethod,
    int CustomerId,
    string? CustomerReference,
    string? CustomerEmail);
