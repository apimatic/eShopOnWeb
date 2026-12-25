using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class MaxioSubscriptionEnrollment
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    public string ProductHandle { get; set; } = string.Empty;

    public string SubscriptionReference { get; set; } = string.Empty;

    public int? MaxioSubscriptionId { get; set; }

    public string Status { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAtUtc { get; set; }
}
