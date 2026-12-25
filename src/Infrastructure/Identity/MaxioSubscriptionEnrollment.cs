using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class MaxioSubscriptionEnrollment
{
    public int Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public int? SubscriptionId { get; set; }
    public string SubscriptionReference { get; set; } = string.Empty;
    public DateTimeOffset LastAttemptAt { get; set; }
    public int Version { get; set; }
}
