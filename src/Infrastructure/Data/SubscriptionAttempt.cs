using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// Written before the remote request. A missing response must never cause an automatic retry.
public class SubscriptionAttempt
{
    public string Reference { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public long SiteId { get; set; }
    public string ProductFamilyHandle { get; set; } = null!;
    public string PlanHandle { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
}
