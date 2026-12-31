namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <param name="Reference">Unique identifier for the subscription; the billing system refuses to reuse it.</param>
public record NewSubscription(int CustomerId, string PlanHandle, string Reference);
