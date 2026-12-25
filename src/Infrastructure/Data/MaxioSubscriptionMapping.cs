using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Durable link between an eShopOnWeb account and its current Maxio enrollment per plan.
/// Maxio remains authoritative for the customer's and subscription's current state.
/// </summary>
public class MaxioSubscriptionMapping
{
    public int Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public long MaxioCustomerId { get; set; }
    public long? MaxioSubscriptionId { get; set; }
    public string State { get; set; } = "pending";
    public string? Reference { get; set; }
    public int Attempt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
}
