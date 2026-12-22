namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Outcome of a subscribe request.
/// </summary>
/// <param name="Subscription">The subscription the caller now holds.</param>
/// <param name="AlreadyExisted">True when the request was settled against a subscription that already existed (idempotent replay), false when this request created it.</param>
public sealed record SubscriptionResult(Subscription Subscription, bool AlreadyExisted);