using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// An insert-or-fail claim on one intent (a primary key is refused by every store): whoever inserts it
/// does the provider write, everyone else waits for the recorded result.
/// </summary>
public class StudioClaim
{
    public string Key { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
