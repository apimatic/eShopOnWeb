using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write, taken before Maxio is called. The primary key is the claim key,
/// so the store refuses a second concurrent claim for the same operation.
/// </summary>
public class BillingClaim
{
    [Key]
    [MaxLength(300)]
    public string Key { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
