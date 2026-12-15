using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public int? ProductId { get; set; }
    public string? CustomerReference { get; set; }
    public long BalanceInCents { get; set; }
    public long? CurrentBillingAmountInCents { get; set; }

    /// <summary>
    /// True when the shopper owes nothing on the subscription.
    /// </summary>
    public bool Paid { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? OnHoldAt { get; set; }
    public DateTimeOffset? AutomaticallyResumeAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}
