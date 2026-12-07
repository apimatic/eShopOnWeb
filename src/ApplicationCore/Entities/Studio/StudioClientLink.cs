using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// Links an eShop identity to the Mindbody client created for it.
/// The username is the primary key, so a shopper is linked at most once.
/// </summary>
public class StudioClientLink : IAggregateRoot
{
    public string Username { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public long? UniqueId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
