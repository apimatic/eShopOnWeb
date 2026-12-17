using System;
using System.Linq;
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
/// Lists the authenticated user's Maxio subscriptions.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(user, subscriptionService, cancellationToken);
            })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        ClaimsPrincipal user,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken = default)
    {
        var userName = SubscriptionEndpointHelpers.GetUserName(user);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await subscriptionService.GetSubscriptionsAsync(userName, cancellationToken);
            var response = new MySubscriptionsResponse(Guid.NewGuid());
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDtoMapper.ToDto));
            return Results.Ok(response);
        }
        catch (SubscriptionValidationException exception)
        {
            return SubscriptionEndpointHelpers.FromValidationException(exception);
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
