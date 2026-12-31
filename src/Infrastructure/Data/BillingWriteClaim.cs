using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed class BillingWriteClaim
{
    [MaxLength(64)]
    public string Id { get; set; } = "";

    public int? ProviderId { get; set; }
}
