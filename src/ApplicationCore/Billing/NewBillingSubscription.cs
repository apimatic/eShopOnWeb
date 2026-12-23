namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <param name="CollectByInvoice">
/// True to bill the subscription by invoice (the shopper pays each invoice themselves) instead of charging a
/// payment method on file automatically. The store captures no payment method, so this is how a plan that
/// does not require one is enrolled.
/// </param>
public sealed record NewBillingSubscription(string Reference, string CustomerReference, string PlanHandle, bool CollectByInvoice);
