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

/// <summary>Cancels one of the shopper's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionEndpoint.Request, ISubscriptionService>
{
    public record Request(string? UserName, int SubscriptionId);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                return await HandleAsync(new Request(SubscriptionEndpointSupport.UserName(user), subscriptionId), service);
            })
            .Produces<SubscriptionDto>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(Request request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.RunAsync(async () =>
            request.UserName is null
                ? Results.Unauthorized()
                : Results.Ok(await service.CancelAsync(request.UserName, request.SubscriptionId)));
}
