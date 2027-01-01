using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class MaxioSubscriptionEnrollment
{
    public string Key { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public string Status { get; set; } = "Pending";
    public DateTime LastAttemptAt { get; set; }
}
