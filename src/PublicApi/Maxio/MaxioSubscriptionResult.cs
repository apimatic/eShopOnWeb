namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Outcome of a subscribe request. <see cref="AlreadyExisted"/> is true when the
/// subscription was already in place before this call created it — the provider-side
/// existing-subscription check, a duplicate-claim conflict, or an ambiguous-write
/// reconciliation found it — and the endpoint answers 200 instead of 201.
/// </summary>
/// <param name="Subscription">The subscription the caller now holds.</param>
/// <param name="AlreadyExisted">True when this call did not create the subscription.</param>
public record MaxioSubscriptionResult(MaxioSubscriptionInfo Subscription, bool AlreadyExisted);