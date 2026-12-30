using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A durable write reservation. Presence blocks another create, including after a crash.
public class BillingClaim
{
    [Key, MaxLength(450)]
    public string Id { get; set; } = null!;
    public bool IsComplete { get; set; }
    public int? ProviderId { get; set; }
}
