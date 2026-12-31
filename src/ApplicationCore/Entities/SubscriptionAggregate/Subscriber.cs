namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// The eShopOnWeb user as the billing system needs to know them.
/// </summary>
/// <param name="Reference">
/// Stable, unique key for the user. It is stored on the billing customer, so it must survive
/// application restarts and re-seeding.
/// </param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);

/// <summary>
/// The outcome of a subscribe request.
/// </summary>
/// <param name="AlreadySubscribed">
/// True when the shopper already held this plan and nothing new was created.
/// </param>
public record SubscribeResult(CustomerSubscription Subscription, bool AlreadySubscribed);
