using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the caller's own subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, MaxioSubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioSubscriptionService service, HttpContext http) => await HandleAsync(service, http))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MaxioSubscriptionService service, HttpContext http) =>
        SubscriptionResults.RunAsync(async () =>
        {
            var response = new MySubscriptionsResponse(Guid.NewGuid());
            var subs = await service.ListMineAsync(http.User.Identity?.Name, http.RequestAborted);
            response.Subscriptions = new(subs);
            return Results.Ok(response);
        });
}
