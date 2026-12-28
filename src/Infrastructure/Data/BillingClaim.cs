using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class BillingClaim
{
    [Key, MaxLength(180)]
    public string Id { get; set; } = string.Empty;
    public int? ProviderId { get; set; }
}
