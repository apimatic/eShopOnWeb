namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Everything needed to enroll an eShopOnWeb user in a Maxio subscription plan.
/// </summary>
/// <param name="UserId">Stable eShopOnWeb identity user id (used to derive the Maxio customer/subscription references).</param>
/// <param name="UserName">Account user name; used as a fallback source for the Maxio customer name.</param>
/// <param name="Email">Account e-mail address; required by Maxio when creating the customer.</param>
/// <param name="ProductHandle">Handle of the Maxio plan (product) to subscribe to.</param>
/// <param name="FirstName">Optional display first name override.</param>
/// <param name="LastName">Optional display last name override.</param>
public record SubscriptionSignup(
    string UserId,
    string UserName,
    string Email,
    string ProductHandle,
    string? FirstName = null,
    string? LastName = null);