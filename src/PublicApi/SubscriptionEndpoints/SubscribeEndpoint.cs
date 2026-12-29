using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the caller to a plan (idempotent per caller and plan)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, IMaxioSubscriptionGateway gateway) =>
            {
                request ??= new SubscribeRequest();
                var userName = SubscriptionEndpointSupport.UserName(user);
                var identity = await userManager.FindByNameAsync(userName);
                if (string.IsNullOrWhiteSpace(identity?.Email))
                    throw new MaxioGatewayException(HttpStatusCode.UnprocessableEntity, "The account has no email address, which billing requires.");

                var outcome = await gateway.SubscribeAsync(userName, identity.Email, request.PlanHandle, request.CorrelationId().ToString());
                var response = new SubscriptionResponse(request.CorrelationId()) { Subscription = outcome.Subscription };
                return outcome.Changed
                    ? Results.Created($"api/my-subscriptions", response)
                    : Results.Ok(response);
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.TAG);
    }
}
