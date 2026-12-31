namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations are performed.
/// </summary>
/// <param name="UserName">Canonical user name, as stored rather than as typed at login.</param>
public record Subscriber(string UserName, string Email);
