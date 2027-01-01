using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Durable link and in-flight reservation for one user and Maxio plan.
/// A null subscription id means a request was reserved but has not yet been
/// confirmed in Maxio.
/// </summary>
public class MaxioSubscriptionEnrollment
{
    public int Id { get; set; }
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public int CustomerId { get; set; }
    public int? SubscriptionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
