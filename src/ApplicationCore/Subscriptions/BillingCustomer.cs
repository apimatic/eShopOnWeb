namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The billing provider's record of a shopper.
/// </summary>
/// <param name="Id">Provider-assigned customer id.</param>
/// <param name="Reference">The eShopOnWeb buyer id the customer was created for.</param>
public sealed record BillingCustomer(long Id, string? Reference);

/// <summary>
/// Details needed to create a shopper's record at the billing provider.
/// </summary>
/// <param name="Reference">The eShopOnWeb buyer id; the provider keeps it unique.</param>
public sealed record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);

/// <summary>
/// A subscription to create at the billing provider.
/// </summary>
/// <param name="CustomerId">Provider id of the customer being enrolled.</param>
/// <param name="PlanHandle">Handle of the plan to enroll the customer in.</param>
/// <param name="Reference">Unique reference for the subscription; doubles as its idempotency key.</param>
public sealed record NewSubscription(long CustomerId, string PlanHandle, string Reference);
