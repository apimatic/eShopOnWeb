using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a billing write, taken before the billing system is called.
/// The primary key (<see cref="Key"/>) makes the store refuse a second claim for the same operation.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = "pending";
    public string? ExternalId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
