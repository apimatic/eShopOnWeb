namespace Microsoft.eShopWeb.ApplicationCore.Models.Billing;

/// <summary>
/// The state of a subscription as reported by the billing system of record.
/// </summary>
public sealed record SubscriptionSnapshot(
    int SubscriptionId,
    string Reference,
    string State,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? PricePointId,
    string? NextBillingDate,
    string? CurrentPeriodEndsAt,
    string? PaymentCollectionMethod,
    bool IsExisting);
