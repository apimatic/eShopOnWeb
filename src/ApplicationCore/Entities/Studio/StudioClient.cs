using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// Links an eShop identity (JWT name, upper-cased) to its Mindbody client. The primary key is the
/// claim: a second "create" for the same identity is refused by the store.
/// </summary>
public class StudioClient
{
    public const string Pending = "Pending";
    public const string Active = "Active";

    public string UserKey { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string State { get; set; } = Pending;
    public DateTime ClaimedAtUtc { get; set; }
}
