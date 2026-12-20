using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A subscribeable plan offered by the configured Maxio product family.</summary>
public sealed class SubscriptionPlanDto
{
    public int ProductId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Interval { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
}

/// <summary>Plan/price/state information for a subscription, as reported by Maxio.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public int ProductId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public decimal? Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? NextBillingDate { get; set; }
    public string? ActivatedAt { get; set; }
    public string CustomerReference { get; set; } = string.Empty;
}

/// <summary>Outcome of a subscribe attempt. <see cref="Created"/> is false when an
/// existing subscription was returned instead of a new one being created.</summary>
public sealed class SubscribeResult
{
    public SubscriptionDto Subscription { get; set; } = new();
    public bool Created { get; set; }
}

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(string customerReference, string? planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string customerReference, CancellationToken cancellationToken);
}
