using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Ensures a Maxio customer exists for the
/// eShopOnWeb user and enrolls them in the plan; safe to call repeatedly (idempotent).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(request, user, subscriptionService);
            })
           .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ClaimsPrincipal user,
        ISubscriptionService subscriptionService)
    {
        var userId = AuthenticatedUser.GetUserId(user);
        if (userId is null)
        {
            return Results.Unauthorized();
        }

        var response = new CreateSubscriptionResponse();

        var command = new SubscribeCommand(
            userId,
            AuthenticatedUser.GetUserName(user),
            AuthenticatedUser.GetEmail(user) ?? user.Identity?.Name,
            request.ProductHandle);

        var result = await subscriptionService.SubscribeAsync(command, CancellationToken.None);

        response.Subscription = result.Subscription;
        response.AlreadySubscribed = result.AlreadySubscribed;
        response.MaxioCustomerId = result.MaxioCustomerId;

        return result.AlreadySubscribed
            ? Results.Ok(response)
            : Results.Created($"api/subscriptions/{result.Subscription.Id}", response);
    }
}