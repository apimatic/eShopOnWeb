using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>Link between an eShop identity and its (single) Mindbody client. The row is the claim for creating that client.</summary>
public class StudioClientLink
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    /// <summary>eShop user id (primary key => at most one client per user).</summary>
    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public int Revision { get; set; }
}
