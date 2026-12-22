using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A Maxio subscription belonging to the caller, projected for the eShopOnWeb account view.
/// <see cref="State"/> is the provider's raw subscription state ("active", "past_due", …).
/// <see cref="NextBillingAt"/> may be null when the provider did not send it —
/// <see cref="CurrentPeriodEndsAt"/> is the declared period-end fact returned alongside.
/// </summary>
public class CustomerSubscriptionDto
{
    public int? Id { get; set; }
    public string? State { get; set; }
    public string? Reference { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public long? ProductPriceInCents { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
}