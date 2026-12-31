using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class BillingWriteClaim
{
    [Key]
    [MaxLength(64)]
    public string Key { get; init; } = null!;

    public int? ProviderId { get; set; }
}
