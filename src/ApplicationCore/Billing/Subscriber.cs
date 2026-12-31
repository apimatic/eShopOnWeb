namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user on whose behalf billing calls are made.
/// </summary>
/// <param name="Reference">Stable key linking the eShopOnWeb user to their billing customer record.</param>
/// <param name="Email">Null when the account has no usable email address.</param>
public record Subscriber(string Reference, string? Email);
