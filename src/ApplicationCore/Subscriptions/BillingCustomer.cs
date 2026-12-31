namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public record BillingCustomer(int Id, string Reference) : IBillingRecord;
