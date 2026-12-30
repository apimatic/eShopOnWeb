using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the calling shopper to a plan (idempotent per user and plan).</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionEndpointSupport>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, SubscriptionEndpointSupport support) => await HandleAsync(request, support))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionEndpointSupport support) =>
        support.RunAsync(request.CorrelationId(), "subscribe", async caller =>
        {
            var sub = await support.Service.SubscribeAsync(caller, request.PlanHandle ?? "", support.RequestAborted);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}
