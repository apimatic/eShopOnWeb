namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioSubscriptionLink
{
    public string SubscriptionKey { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public string ProductHandle { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;

    public int? MaxioSubscriptionId { get; set; }

    public System.DateTimeOffset UpdatedAtUtc { get; set; } = System.DateTimeOffset.UtcNow;
}
