namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed record MaxioSubscriptionCreateRequest(
    string ProductHandle,
    long CustomerId,
    string PaymentCollectionMethod);
