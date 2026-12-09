using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one Maxio write, so two identical requests produce one provider write.
/// The key is the primary key: inserting a second row with the same key is refused by the store.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    /// <summary>The first request's recorded result; null while that request is still in flight.</summary>
    public string? Result { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
