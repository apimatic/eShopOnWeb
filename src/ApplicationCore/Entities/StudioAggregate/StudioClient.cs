using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>Link between an eShop identity (user name) and its Mindbody client. The row is the creation claim: its key is the user name.</summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Active = "Active";
    public const string Unknown = "Unknown";

    public string UserName { get; set; } = string.Empty;
    public string NewId { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public string Status { get; set; } = Creating;
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public DateTime CreatedUtc { get; set; }
}
