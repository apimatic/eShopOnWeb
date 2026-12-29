using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the signed-in shopper's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsEndpoint.Request, ISubscriptionService>
{
    public record Request(string? UserName, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, HttpContext http, ISubscriptionService service) =>
            {
                return await HandleAsync(new Request(SubscriptionEndpointSupport.UserName(user), http.RequestAborted), service);
            })
            .Produces<System.Collections.Generic.IReadOnlyList<SubscriptionDto>>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(Request request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.RunAsync(async () =>
            request.UserName is null
                ? Results.Unauthorized()
                : Results.Ok(await service.ListMineAsync(request.UserName, request.Ct)));
}
