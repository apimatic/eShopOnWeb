using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a Maxio write, so a second concurrent caller is refused by the store
/// (primary-key conflict) before it reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
