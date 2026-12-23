using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A primary-key claim is inserted before a provider write, including across hosts.
public class BillingClaim
{
    [Key, MaxLength(200)]
    public string Key { get; set; } = null!;
    [Required, MaxLength(200)]
    public string Reference { get; set; } = null!;
}
