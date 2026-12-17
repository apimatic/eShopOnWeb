using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a Maxio subscription plan.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, user, subscriptionService, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ClaimsPrincipal user,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken = default)
    {
        var userName = SubscriptionEndpointHelpers.GetUserName(user);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var planHandle = request?.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return Results.BadRequest(new { error = "planHandle is required." });
        }

        try
        {
            var result = await subscriptionService.SubscribeAsync(userName, planHandle, cancellationToken);
            var response = new CreateSubscriptionResponse(request!.CorrelationId())
            {
                Subscription = SubscriptionDtoMapper.ToDto(result.Subscription),
                Created = result.Created
            };

            return result.Created
                ? Results.Created($"/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionValidationException exception)
        {
            return SubscriptionEndpointHelpers.FromValidationException(exception);
        }
        catch (SubscriptionPlanNotFoundException exception)
        {
            return SubscriptionEndpointHelpers.FromPlanNotFoundException(exception);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointHelpers.FromMaxioApiException(exception);
        }
        catch (MaxioConfigurationException exception)
        {
            return SubscriptionEndpointHelpers.FromConfigurationException(exception);
        }
    }
}
