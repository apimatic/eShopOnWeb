namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The eShopOnWeb user on whose behalf billing operations are performed.</summary>
public record Subscriber(string UserName, string Email);
