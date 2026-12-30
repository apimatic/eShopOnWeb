using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, SubscriptionEndpointSupport>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SubscriptionEndpointSupport support) =>
            {
                return await HandleAsync(new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, support);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CancelSubscriptionRequest request, SubscriptionEndpointSupport support) =>
        support.RunAsync(request.CorrelationId(), "cancel subscription", async caller =>
        {
            var sub = await support.Service.CancelAsync(caller, request.SubscriptionId, support.RequestAborted);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}
