using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a write to the billing system. The primary key (<see cref="Key"/>) is refused by the store
/// when a second request tries to claim the same write, so two callers never both reach the provider.
/// </summary>
public class MaxioClaim : IAggregateRoot
{
    public string Key { get; private set; } = string.Empty;
    public string Kind { get; private set; } = string.Empty;
    public int? ExternalId { get; set; }
    public string? ExternalReference { get; set; }
    public DateTime CreatedAtUtc { get; private set; }

    private MaxioClaim() { }

    public MaxioClaim(string key, string kind, string? externalReference = null)
    {
        Key = key;
        Kind = kind;
        ExternalReference = externalReference;
        CreatedAtUtc = DateTime.UtcNow;
    }
}
