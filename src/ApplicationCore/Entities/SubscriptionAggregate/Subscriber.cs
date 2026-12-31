namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// The shop user as the billing system knows them. <see cref="Reference"/> is the stable key that links
/// the two: the billing system allows only one customer per reference.
/// </summary>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);

public record BillingCustomer(int Id);

public record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);
