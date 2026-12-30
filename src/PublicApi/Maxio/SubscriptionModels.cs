using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

public class PlanListResult
{
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();
    /// <summary>True when the plan walk hit the page cap, so the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public decimal Price { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

/// <summary>A failure of the subscription capability, already mapped to the HTTP status the caller should see.</summary>
public class SubscriptionException : Exception
{
    public HttpStatusCode Status { get; }
    public SubscriptionException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

public interface ISubscriptionService
{
    Task<PlanListResult> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(CallerIdentity caller, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> GetMineAsync(CallerIdentity caller, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(CallerIdentity caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(CallerIdentity caller, int subscriptionId, CancellationToken ct);
}

/// <summary>The eShopOnWeb user derived from the JWT. Reference is the stable Maxio customer reference.</summary>
public record CallerIdentity(string Reference, string? Email, string UserName);
