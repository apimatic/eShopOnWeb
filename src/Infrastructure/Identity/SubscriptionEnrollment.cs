using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable reservation, created before sending a subscription signup to Maxio.
public class SubscriptionEnrollment
{
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
}
