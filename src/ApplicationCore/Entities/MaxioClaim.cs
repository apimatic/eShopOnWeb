using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write to Maxio (the billing system of record) so that a second
/// caller is refused by the primary key, never by Maxio. Also records the Maxio id once known.
/// </summary>
public class MaxioClaim : IAggregateRoot
{
    public string Key { get; private set; }
    public string? ExternalId { get; set; }
    public DateTime CreatedUtc { get; private set; }

    public MaxioClaim(string key)
    {
        Key = key;
        CreatedUtc = DateTime.UtcNow;
    }
}
