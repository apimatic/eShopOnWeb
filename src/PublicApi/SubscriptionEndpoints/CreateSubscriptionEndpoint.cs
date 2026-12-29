using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the caller to a plan (idempotent per caller and plan)</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeApiRequest request, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                var name = user.FindFirstValue(ClaimTypes.Name);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                return await HandleAsync(request, service, name);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleAsync(SubscribeApiRequest request, ISubscriptionService service, string userName)
    {
        var (sub, created) = await service.SubscribeAsync(userName, request.PlanHandle ?? "", default);
        var response = new SubscriptionResponse(request.CorrelationId()) { Subscription = sub };
        return created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
