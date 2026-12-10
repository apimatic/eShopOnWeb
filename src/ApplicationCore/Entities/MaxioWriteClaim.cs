using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a Maxio write. The primary key is the claim key, so a second concurrent
/// claim for the same operation is refused by the store before the SDK is called.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
