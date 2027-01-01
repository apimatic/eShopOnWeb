using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioSubscriptionSignup
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    public ApplicationUser User { get; set; } = null!;
    public string ProductHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public string UniquenessToken { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
