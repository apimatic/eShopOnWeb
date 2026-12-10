using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A durable claim taken before a Maxio write so a second caller of the same operation is refused by the primary key.
/// </summary>
public class MaxioOperationClaim
{
    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public string? ResultRef { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Unknown = "Unknown";
}
