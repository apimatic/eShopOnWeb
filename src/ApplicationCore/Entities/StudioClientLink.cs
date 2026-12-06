using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links an eShop identity (JWT user name) to its Mindbody client. The primary key (the user name) is the
/// claim that makes "create the client once" hold under concurrency.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Linked = "Linked";

    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
