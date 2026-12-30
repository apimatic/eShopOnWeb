using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the calling shopper's subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, SubscriptionEndpointSupport>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionEndpointSupport support) => await HandleAsync(new ListMySubscriptionsRequest(), support))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ListMySubscriptionsRequest request, SubscriptionEndpointSupport support) =>
        support.RunAsync(request.CorrelationId(), "list my subscriptions", async caller =>
        {
            var subs = await support.Service.GetMineAsync(caller, support.RequestAborted);
            return Results.Ok(new ListMySubscriptionsResponse(request.CorrelationId()) { Subscriptions = subs });
        });
}
