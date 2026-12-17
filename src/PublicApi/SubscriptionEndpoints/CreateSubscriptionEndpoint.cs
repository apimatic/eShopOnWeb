using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, user, subscriptionService, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService)
    {
        return HandleAsync(request, user, subscriptionService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ClaimsPrincipal user,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken)
    {
        var productHandle = request.ResolveProductHandle();
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            return Results.BadRequest(new
            {
                statusCode = StatusCodes.Status400BadRequest,
                message = "productHandle is required."
            });
        }

        var userName = SubscriptionEndpointMappings.GetUserName(user);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var email = SubscriptionEndpointMappings.ResolveEmail(userName);
        var result = await subscriptionService.SubscribeAsync(
            userName,
            email,
            productHandle,
            request.ResolveProductPricePointHandle(),
            cancellationToken);

        var response = new CreateSubscriptionResponse
        {
            Created = result.Created,
            Subscription = SubscriptionEndpointMappings.ToDto(result.Subscription)
        };

        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
