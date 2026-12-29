using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class PlanRequestBody
{
    public string? PlanHandle { get; set; }
}

internal static class SubscriptionEndpointSupport
{
    public static async Task<CallerIdentity?> ResolveAsync(ClaimsPrincipal user, CallerIdentityResolver resolver) =>
        await resolver.ResolveAsync(user);

    public static async Task<IResult> Execute(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { statusCode = (int)ex.Status, message = ex.Message }, statusCode: (int)ex.Status);
        }
    }
}

/// <summary>Everything an endpoint handler needs about one call; resolved from the JWT and route in the route lambda.</summary>
public class SubscriptionRequest : BaseRequest
{
    public CallerIdentity? Caller { get; init; }
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
    public CancellationToken Cancellation { get; init; }
}
