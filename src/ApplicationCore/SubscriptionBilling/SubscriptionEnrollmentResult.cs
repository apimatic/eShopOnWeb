namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// Result of a subscribe request. <see cref="ProviderStatusCode"/> carries the billing
/// provider's own status when it rejected the call (4xx means the caller can act on it).
/// </summary>
public sealed record SubscriptionEnrollmentResult(
    SubscriptionEnrollmentStatus Status,
    string? Message,
    int? ProviderStatusCode,
    SubscriptionInfo? Subscription);