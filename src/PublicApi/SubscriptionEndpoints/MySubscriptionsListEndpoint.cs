using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions (Maxio is the source of truth)
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ISubscriptionService service) => await HandleAsync(http, service))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext http, ISubscriptionService service)
    {
        var response = new ListMySubscriptionsResponse(System.Guid.NewGuid());
        var user = SubscriptionEndpointSupport.UserName(http.User);
        if (user is null) return Results.Unauthorized();
        try
        {
            var subs = await service.ListMineAsync(user, http.RequestAborted);
            response.Subscriptions = new(subs);
            response.Count = subs.Count;
            return Results.Ok(response);
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.Failure(http, ex, response.CorrelationId());
        }
    }
}
