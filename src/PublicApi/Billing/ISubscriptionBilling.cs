using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The authenticated eShopOnWeb shopper, as the billing system needs to see them.</summary>
public record BillingCaller(string Reference, string Email, string FirstName, string LastName);

public record PlanInfo(string Handle, string Name, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record PlanList(IReadOnlyList<PlanInfo> Plans, bool Truncated);

public record SubscriptionInfo(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long PriceInCents,
    decimal Price,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

/// <summary>A billing failure carrying the HTTP status the caller should see.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

public interface ISubscriptionBilling
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionInfo> SubscribeAsync(BillingCaller caller, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionInfo>> ListSubscriptionsAsync(BillingCaller caller, CancellationToken ct);
    Task<SubscriptionInfo> SwitchPlanAsync(BillingCaller caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionInfo> CancelAsync(BillingCaller caller, int subscriptionId, CancellationToken ct);
}
