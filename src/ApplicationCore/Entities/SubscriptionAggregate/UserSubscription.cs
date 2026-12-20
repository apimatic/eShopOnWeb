using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Local mapping from an eShopOnWeb user to their Maxio customer/subscription. Maxio remains
/// the system of record; this row makes repeat requests idempotent and avoids a lookup on
/// every account read.
/// </summary>
public class UserSubscription : BaseEntity
{
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public int PriceInCents { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public long MaxioCustomerId { get; set; }
    public long MaxioSubscriptionId { get; set; }
    public string Reference { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public void UpdateFromMaxio(MaxioSubscription subscription, SubscriptionPlan plan)
    {
        PlanName = plan.Name;
        PriceInCents = subscription.PriceInCents != 0 ? subscription.PriceInCents : plan.PriceInCents;
        State = subscription.State;
        NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public SubscriptionView ToView() => new(
        UserId,
        PlanHandle,
        PlanName,
        PriceInCents,
        State,
        NextBillingAt,
        MaxioCustomerId,
        MaxioSubscriptionId,
        Reference,
        CreatedAtUtc,
        UpdatedAtUtc);
}
