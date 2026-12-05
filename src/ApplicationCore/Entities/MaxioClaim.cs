using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A short-lived claim taken before a billing write is sent to Maxio, so that a second identical request
/// is stopped (primary-key conflict) before it reaches the billing provider.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
