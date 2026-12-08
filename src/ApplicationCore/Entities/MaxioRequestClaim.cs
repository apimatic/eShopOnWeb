using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key is the deterministic
/// request key, so a second concurrent request for the same operation is refused by the store.
/// </summary>
public class MaxioRequestClaim
{
    public const string PENDING = "Pending";
    public const string DONE = "Done";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public long? ResultId { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
}
