using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioSubscriptionLink
{
    public string ClaimKey { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public string ProductHandle { get; set; } = string.Empty;

    public string SubscriptionReference { get; set; } = string.Empty;

    public int? SubscriptionId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
}
