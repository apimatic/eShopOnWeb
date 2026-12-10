using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a non-repeatable Maxio write. The primary key rejects a second claimant.
/// </summary>
public class MaxioWriteClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
