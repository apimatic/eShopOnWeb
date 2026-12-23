using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioSubscriptionMapping
{
    public string OperationKey { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string AttemptReference { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public int? SubscriptionId { get; set; }
    public string Status { get; set; } = "Reserved";
    public DateTimeOffset UpdatedAt { get; set; }
}
