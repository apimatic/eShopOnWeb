namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

/// <summary>
/// Subset of the spec's Customer schema (maxio-spec/maxio/components/schemas/Customer.yaml)
/// consumed by eShopOnWeb. Serialized with a snake_case naming policy, so these property names
/// map 1:1 onto the spec's JSON fields (first_name, last_name, email, reference, id, ...).
/// </summary>
public class MaxioCustomer
{
    public int Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Reference { get; set; }
}