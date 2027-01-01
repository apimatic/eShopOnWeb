using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// An immutable reservation is written before sending a money-moving request.
public class SubscriptionSignup
{
    public long SiteId { get; set; }
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public Guid Token { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
