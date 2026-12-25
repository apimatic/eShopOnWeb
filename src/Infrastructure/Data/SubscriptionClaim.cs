using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>Durable ownership and recovery record for one provider write.</summary>
public class SubscriptionClaim
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string? ProductHandle { get; set; }
    public int? ProviderId { get; set; }
    public string State { get; set; } = "Pending";
    public DateTimeOffset UpdatedAt { get; set; }
}
