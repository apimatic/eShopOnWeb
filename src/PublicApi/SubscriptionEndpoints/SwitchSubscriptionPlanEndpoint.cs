using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : SubscriptionRequestBase
{
    [JsonIgnore]
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move to (one of <c>GET api/subscription-plans</c>).</summary>
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Moves one of the calling shopper's subscriptions to another plan, immediately. Idempotent: a subscription
/// already on that plan is returned unchanged.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, HttpContext httpContext, ISubscriptionBillingService billing) =>
            {
                request.SubscriptionId = subscriptionId;
                request.UserName = httpContext.User.Identity?.Name ?? string.Empty;
                request.RequestAborted = httpContext.RequestAborted;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        if (string.IsNullOrWhiteSpace(request.UserName))
            return Results.Unauthorized();

        var outcome = await billing.SwitchPlanAsync(request.UserName, request.SubscriptionId, request.PlanHandle ?? string.Empty, request.RequestAborted);

        return Results.Ok(new SubscriptionChangeResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.From(outcome.Subscription),
            Changed = outcome.Changed,
        });
    }
}
