using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a non-repeatable write to Maxio. The primary key (ClaimKey) makes a second claim for the
/// same operation fail at the store, so a duplicate caller is stopped before it reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
