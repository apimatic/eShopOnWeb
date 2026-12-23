namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="Subscription">Null only when <paramref name="Outcome"/> is <see cref="SubscribeOutcome.Pending"/>.</param>
public sealed record SubscribeResult(SubscribeOutcome Outcome, string PlanHandle, BillingSubscription? Subscription);
