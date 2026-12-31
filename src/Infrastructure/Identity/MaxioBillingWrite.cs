using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class MaxioBillingWrite
{
    [Key, MaxLength(64)]
    public string Key { get; set; } = null!;

    public int? ProviderId { get; set; }
}
