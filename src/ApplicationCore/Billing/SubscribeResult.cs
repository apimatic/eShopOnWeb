namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="WasCreated">False when the user already held the plan and the existing subscription was returned.</param>
public record SubscribeResult(PlanSubscription Subscription, bool WasCreated);
