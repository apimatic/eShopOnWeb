using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record BillingUser(string Id, string? Email, string? UserName);

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int? Interval, string? IntervalUnit, bool RequiresPaymentMethod);

public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public record SubscriptionView(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? NextAssessmentAt,
    bool Active);

/// <summary>A failure already translated to a caller-safe HTTP status and message.</summary>
public class BillingException : Exception
{
    public HttpStatusCode Status { get; }
    public BillingException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

public interface ISubscriptionBillingService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionView> SubscribeAsync(BillingUser user, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionView>> ListSubscriptionsAsync(BillingUser user, CancellationToken ct);
    Task<SubscriptionView> SwitchPlanAsync(BillingUser user, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionView> CancelAsync(BillingUser user, int subscriptionId, CancellationToken ct);
}
