using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write. The primary key is the claim key, so a second claim on the
/// same key is refused by the store before the billing system is called.
/// </summary>
public class BillingClaim
{
    [Key]
    [MaxLength(300)]
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
