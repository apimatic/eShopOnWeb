using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the caller to a plan. A repeat returns the existing live subscription (200).</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscribeBody body, SubscriptionBillingService service) =>
                await HandleAsync(new SubscribeRequest(user.Identity!.Name!, body.PlanHandle), service))
            .Produces<SubscriptionDto>(201)
            .Produces<SubscriptionDto>(200)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionBillingService service)
    {
        var (sub, created) = await service.SubscribeAsync(request.UserName, request.PlanHandle);
        return created ? Results.Created("api/my-subscriptions", sub) : Results.Ok(sub);
    }
}
