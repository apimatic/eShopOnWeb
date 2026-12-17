using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public class SubscriptionClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public string? ProductHandle { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
