using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// The one Mindbody client created for a signed-in eShop identity.
/// </summary>
public class StudioClient : IAggregateRoot
{
    public string Id { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string? Email { get; set; }
    public int HomeLocationId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
