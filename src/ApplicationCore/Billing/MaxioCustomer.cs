namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A customer record in Maxio Advanced Billing.
/// </summary>
public class MaxioCustomer
{
    public long Id { get; set; }

    /// <summary>Unique reference from the calling application (the eShopOnWeb user id).</summary>
    public string? Reference { get; set; }

    public string FirstName { get; set; } = string.Empty;

    public string LastName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;
}