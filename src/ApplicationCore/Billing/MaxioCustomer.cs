namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A Maxio customer, identified in Maxio by a stable reference value that maps 1:1 to an eShopOnWeb user.
/// </summary>
public class MaxioCustomer
{
    public long Id { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string? Email { get; init; }
}