using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan. Idempotent per (caller, plan): when the caller already holds a live
/// subscription to the plan — a double click, a retry, a request that was cut off — that subscription is
/// returned with 200 instead of a second one being created (201).
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, HttpContext httpContext, ISubscriptionBillingService billing) =>
            {
                return await HandleAsync(request, httpContext, billing);
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext httpContext, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        var outcome = await billing.SubscribeAsync(httpContext.User, request.PlanHandle, httpContext.RequestAborted);
        response.Subscription = outcome.Subscription;
        return outcome.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
