using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class BillingWriteClaim
{
    [MaxLength(64)]
    public string Id { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
    public int? ProviderId { get; set; }
}
