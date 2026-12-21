using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Enrolls the authenticated caller in a subscription plan. Ensures (idempotently)
/// that a Maxio customer exists for the caller, then creates — or returns the
/// existing — subscription for the chosen plan.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionBillingService subscriptionBillingService) =>
            {
                var userName = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userName))
                {
                    return Results.Unauthorized();
                }

                // Identity always comes from the verified JWT and the identity store —
                // any UserName/Email values sent in the request body are overwritten.
                var email = (await userManager.FindByNameAsync(userName))?.Email;

                var trustedRequest = new CreateSubscriptionRequest
                {
                    ProductHandle = request?.ProductHandle,
                    UserName = userName,
                    Email = email
                };

                return await HandleAsync(trustedRequest, subscriptionBillingService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.UserName))
        {
            throw new SubscriptionBillingException(StatusCodes.Status401Unauthorized,
                "The authenticated user could not be determined from the request token.");
        }

        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            throw new SubscriptionBillingException(StatusCodes.Status400BadRequest,
                "A plan handle is required. Use GET /api/subscription-plans to list available plans.");
        }

        var result = await subscriptionBillingService.SubscribeAsync(
            request.UserName, request.Email, request.ProductHandle);

        var subscriptionDto = SubscriptionMappings.ToDto(result.Subscription);
        response.Subscription = subscriptionDto;

        return result.WasCreated
            ? Results.Created($"api/subscriptions/{subscriptionDto.Id}", response)
            : Results.Ok(response);
    }
}