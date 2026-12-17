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
/// Subscribes the authenticated user to a Maxio subscription plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeCommand, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, HttpContext context, UserManager<ApplicationUser> userManager, IMaxioBillingService billingService) =>
            {
                var user = await CurrentUserResolver.ResolveAsync(userManager, context.User);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new SubscribeCommand(user, request), billingService);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeCommand command, IMaxioBillingService billingService)
    {
        var outcome = await billingService.SubscribeAsync(command.User, command.ToPurchaseRequest());
        var response = new SubscribeResponse(command.Request.CorrelationId())
        {
            Subscription = SubscriptionDtoMapper.Map(outcome.Subscription),
            AlreadyExisted = !outcome.Created
        };

        return outcome.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
