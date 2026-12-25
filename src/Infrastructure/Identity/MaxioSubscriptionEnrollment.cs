using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioSubscriptionEnrollment
{
    public string UserId { get; set; } = null!;
    public string PlanHandle { get; set; } = null!;
    public int? CustomerId { get; set; }
    public int? SubscriptionId { get; set; }
    public string SubscriptionReference { get; set; } = null!;
    public string State { get; set; } = "Pending";
    public DateTimeOffset CreatedAtUtc { get; set; }
}
