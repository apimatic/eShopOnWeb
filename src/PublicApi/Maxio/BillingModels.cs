using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public enum BillingFailure
{
    BadRequest,
    NotFound,
    Conflict,
    Unavailable
}

/// <summary>The one failure type the integration boundary exposes to endpoints.</summary>
public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public int HttpStatus => Failure switch
    {
        BillingFailure.BadRequest => (int)HttpStatusCode.BadRequest,
        BillingFailure.NotFound => (int)HttpStatusCode.NotFound,
        BillingFailure.Conflict => (int)HttpStatusCode.Conflict,
        _ => (int)HttpStatusCode.BadGateway
    };
}

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string State { get; set; } = "";
    public bool IsActive { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public string? Reference { get; set; }
}

public record PlanList(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionList(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated);

public interface ISubscriptionBilling
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionList> ListMySubscriptionsAsync(ClaimsPrincipal user, CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal user, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(ClaimsPrincipal user, int subscriptionId, string? planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(ClaimsPrincipal user, int subscriptionId, CancellationToken ct);
}
