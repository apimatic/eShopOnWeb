using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated shopper to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request,
             HttpContext httpContext,
             ISubscriptionBillingService billingService,
             UserManager<ApplicationUser> userManager,
             CancellationToken cancellationToken) =>
            {
                var applicationUser = await SubscriptionEndpointIdentity.ResolveUserAsync(httpContext.User, userManager);
                if (applicationUser is null)
                {
                    return Results.Unauthorized();
                }

                var outcome = await billingService.SubscribeAsync(
                    SubscriptionEndpointIdentity.ToSubscriber(applicationUser),
                    request.ResolvePlanHandle(),
                    cancellationToken);

                var response = new CreateSubscriptionResponse(request.CorrelationId())
                {
                    Subscription = SubscriptionDto.FromModel(outcome.Subscription),
                    AlreadyExisted = outcome.AlreadyExisted
                };

                return outcome.AlreadyExisted
                    ? Results.Ok(response)
                    : Results.Created("api/my-subscriptions", response);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }
}
