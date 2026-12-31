using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

public class MaxioSubscriptionLink
{
    public required string UserId { get; set; }
    public required string ProductHandle { get; set; }
    public required string SubscriptionReference { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public MaxioProvisioningState State { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
