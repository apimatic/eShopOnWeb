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

/// <summary>Moves one of the shopper's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionEndpoint.Request, ISubscriptionService>
{
    public record Request(string? UserName, int SubscriptionId, string? PlanHandle);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchBody body, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                return await HandleAsync(new Request(SubscriptionEndpointSupport.UserName(user), subscriptionId, body?.PlanHandle), service);
            })
            .Produces<SubscriptionDto>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }

    public Task<IResult> HandleAsync(Request request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.RunAsync(async () =>
            request.UserName is null
                ? Results.Unauthorized()
                : Results.Ok(await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle)));
}
