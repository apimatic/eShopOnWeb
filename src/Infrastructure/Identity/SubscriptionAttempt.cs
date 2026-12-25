using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// Persisted before sending a subscription creation request to Maxio.
public class SubscriptionAttempt
{
    public Guid Id { get; set; }
    public string ScopeKey { get; set; } = "";
    public string UserId { get; set; } = "";
    public string FamilyHandle { get; set; } = "";
    public string ProductHandle { get; set; } = "";
}
