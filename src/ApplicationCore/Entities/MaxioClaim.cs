using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim written before a Maxio write is made. The composite primary key (Kind, Key) makes the store
/// refuse a second claimer, so a duplicate request never reaches Maxio.
/// </summary>
public class MaxioClaim
{
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
