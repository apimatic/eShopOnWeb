using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// An in-flight claim on a billing write. The composite primary key (Kind, Key) makes the store refuse a second claim.
/// </summary>
public class MaxioClaim
{
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
