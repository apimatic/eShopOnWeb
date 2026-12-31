using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A subscribe request the billing provider has not confirmed yet.</summary>
public class PendingSubscriptionDto
{
    public string PlanHandle { get; set; } = string.Empty;
    public DateTimeOffset RequestedAt { get; set; }
}
