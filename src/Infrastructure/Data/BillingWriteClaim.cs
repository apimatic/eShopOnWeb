using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class BillingWriteClaim
{
    [Key, MaxLength(64)]
    public string Key { get; set; } = null!;

    [Required, MaxLength(80)]
    public string Reference { get; set; } = null!;

    public DateTimeOffset StartedAt { get; set; }
    public int? ProviderId { get; set; }
}
