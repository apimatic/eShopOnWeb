using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the caller's own subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                var name = user.FindFirstValue(ClaimTypes.Name);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                var subs = await service.ListMySubscriptionsAsync(name, http.RequestAborted);
                return Results.Ok(new ListMySubscriptionsResponse(new ListMySubscriptionsRequest().CorrelationId())
                {
                    Subscriptions = subs.ToList()
                });
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
