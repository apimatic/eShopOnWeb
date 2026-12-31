namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations are performed.
/// </summary>
/// <param name="UserName">The user name exactly as stored by the identity system (not as typed at login).</param>
/// <param name="Email">The address billing correspondence is sent to.</param>
public record Subscriber(string UserName, string Email);
