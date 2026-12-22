using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions of the authenticated user, as recorded in Maxio.
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionSignupService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, ISubscriptionSignupService subscriptionSignupService) =>
            {
                return await HandleAsync(user, subscriptionSignupService);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    /// <summary>
    /// Interface contract member. The identity-aware overload below is what the routed handler
    /// invokes; without an authenticated principal the request cannot be attributed to a user.
    /// </summary>
    public Task<IResult> HandleAsync(ISubscriptionSignupService subscriptionSignupService) =>
        Task.FromResult(Results.Unauthorized());

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionSignupService subscriptionSignupService)
    {
        if (!SubscriptionUserContext.TryResolve(user, out var caller, out var error))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid subscription request",
                detail: error ?? "The request could not be associated with a user identity.");
        }

        var response = new ListMySubscriptionsResponse();

        var subscriptions = await subscriptionSignupService.ListMySubscriptionsAsync(caller.UserId);
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromModel));

        return Results.Ok(response);
    }
}