using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the caller's own subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http) =>
                await HandleAsync(service, SubscriptionEndpointHelper.UserName(http), http.RequestAborted))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }


    public async Task<IResult> HandleAsync(ISubscriptionService service, string userName, System.Threading.CancellationToken ct)
    {
        var subs = await service.GetMySubscriptionsAsync(userName, ct);
        return Results.Ok(new MySubscriptionsResponse { Subscriptions = subs });
    }
}
