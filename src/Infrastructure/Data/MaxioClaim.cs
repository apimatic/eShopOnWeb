using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// A claim taken in the app's own store before a Maxio write. The composite primary key
/// (Kind, Key) makes the store refuse a second claim for the same operation.
/// </summary>
public class MaxioClaim
{
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
