namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Payload for creating a Maxio subscription.
/// <see cref="PaymentCollectionMethod"/> is optional; when null the site default applies.
/// </summary>
public record MaxioSubscriptionDetails(
    string CustomerReference,
    string ProductHandle,
    string Reference,
    string? PaymentCollectionMethod);