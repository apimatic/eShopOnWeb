using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string BillingInterval { get; set; } = "";
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    public static SubscriptionDto From(SubscriptionView v) => new()
    {
        SubscriptionId = v.SubscriptionId,
        PlanHandle = v.PlanHandle,
        PlanName = v.PlanName,
        PriceInCents = v.PriceInCents,
        Price = v.Price,
        BillingInterval = v.BillingInterval,
        State = v.State,
        NextBillingDate = v.NextBillingDate,
        CanceledAt = v.CanceledAt,
    };
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
}

internal static class SubscriptionEndpointSupport
{
    /// <summary>Resolves the caller from the JWT and maps every billing failure to one caller-safe result.</summary>
    public static async Task<IResult> RunAsync(
        ClaimsPrincipal user,
        IShopperDirectory directory,
        CancellationToken ct,
        Func<Shopper, Task<IResult>> action)
    {
        try
        {
            var shopper = await directory.FindByUserNameAsync(user.Identity?.Name, ct);
            if (shopper is null) return Results.Unauthorized();
            return await action(shopper);
        }
        catch (SubscriptionException ex)
        {
            return Failure(ex);
        }
    }

    public static async Task<IResult> RunAnonymousAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (SubscriptionException ex) { return Failure(ex); }
    }

    private static IResult Failure(SubscriptionException ex)
    {
        IResult body = Results.Json(new { error = ex.Message }, statusCode: (int)ex.Status);
        return ex.Retryable ? new RetryAfterResult(body) : body;
    }

    private sealed class RetryAfterResult : IResult
    {
        private readonly IResult _inner;
        public RetryAfterResult(IResult inner) => _inner = inner;
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers["Retry-After"] = "5";
            return _inner.ExecuteAsync(httpContext);
        }
    }
}
