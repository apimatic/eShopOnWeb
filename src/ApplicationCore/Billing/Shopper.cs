namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A registered eShopOnWeb user, as stored (not as typed into a login form).</summary>
public record Shopper(string UserName, string? Email);
