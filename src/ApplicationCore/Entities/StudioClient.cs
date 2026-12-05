using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Claim and record of the studio (Mindbody) client created for an eShop identity. The primary key (the
/// normalised user name) is what refuses a second concurrent creation.
/// </summary>
public class StudioClient
{
    public const string PendingState = "Pending";
    public const string ActiveState = "Active";

    public string UserKey { get; set; } = string.Empty;
    public string State { get; set; } = PendingState;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
}
