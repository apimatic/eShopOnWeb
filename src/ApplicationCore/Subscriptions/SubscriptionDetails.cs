using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The state of a Maxio subscription as it should be shown to a shopper.
/// </summary>
public sealed class SubscriptionDetails
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public int CustomerId { get; set; }
    public string CustomerReference { get; set; } = string.Empty;

    /// <summary>
    /// True when the request matched a subscription that already existed, i.e. no new
    /// subscription was created. Useful for retrying clients and for auditing.
    /// </summary>
    public bool AlreadyExisting { get; set; }
}
