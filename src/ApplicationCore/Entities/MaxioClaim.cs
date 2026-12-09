using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing write, so that two identical requests result in one Maxio write.
/// The primary key is the claim key; inserting a second row with the same key is refused by the store.
/// </summary>
public class MaxioClaim
{
    public const int Pending = 0;
    public const int Done = 1;
    public const int Unknown = 2;

    public string Key { get; set; } = string.Empty;
    public int State { get; set; }
    /// <summary>The reference sent to Maxio with the write; used to re-read the record when the outcome is unknown.</summary>
    public string Reference { get; set; } = string.Empty;
    /// <summary>What the request asked for; a repeat that asks for something else is a conflict.</summary>
    public string Fingerprint { get; set; } = string.Empty;
    /// <summary>The recorded result (JSON) that every waiting caller returns.</summary>
    public string? Result { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
