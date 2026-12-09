

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken in the app's own store before a Maxio write is made. The primary key
/// (<see cref="Key"/>) is what refuses a second concurrent caller.
/// </summary>
public class MaxioClaim
{
    public string Key { get; set; } = string.Empty;
    public string? Value { get; set; }
    public System.DateTime CreatedUtc { get; set; } = System.DateTime.UtcNow;
}
