using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write. The string primary key is what refuses a second concurrent caller
/// before the call to Maxio is made. State is "InFlight" or "Unknown" (outcome not settled).
/// </summary>
public class MaxioClaim : IAggregateRoot
{
    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = "InFlight";
    public string? Reference { get; set; }
    public DateTime CreatedUtc { get; set; }
}
