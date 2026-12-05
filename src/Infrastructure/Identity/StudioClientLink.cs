using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Links an eShop user to the studio client created for them. The primary key is the claim:
/// only one first booking per user can insert the row.
/// </summary>
public class StudioClientLink
{
    [Key]
    [MaxLength(256)]
    public string UserName { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? ClientId { get; set; }

    public long? UniqueId { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A claim on a studio write (booking or cancel). The primary key is the logical request.
/// </summary>
public class StudioClaim
{
    [Key]
    [MaxLength(300)]
    public string Key { get; set; } = string.Empty;

    [MaxLength(256)]
    public string UserName { get; set; } = string.Empty;

    [MaxLength(16)]
    public string Kind { get; set; } = string.Empty;

    public bool Done { get; set; }

    public long? ResultId { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
