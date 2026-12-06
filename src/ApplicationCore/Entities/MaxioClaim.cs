using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a billing write is sent to Maxio, so a second identical
/// request is stopped before it reaches the provider. Holds no billing data.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
