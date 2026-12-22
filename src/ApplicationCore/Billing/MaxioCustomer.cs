namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A Maxio customer. The <see cref="Reference"/> is the unique, application-assigned identifier
/// used to map an eShopOnWeb user to their Maxio customer record.
/// </summary>
public class MaxioCustomer
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Organization { get; set; }
}