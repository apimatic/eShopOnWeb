using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a non-repeatable write to the billing provider. The key is the primary key, so the
/// store refuses a second claim for the same operation.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    /// <summary>Concurrency token: changes whenever the claim is taken over.</summary>
    public string Token { get; set; } = string.Empty;
    /// <summary>The per-attempt reference sent to Maxio, then the id of what it created.</summary>
    public string? Result { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
