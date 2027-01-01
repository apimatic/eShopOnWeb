using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
                HttpContext context,
                MaxioSubscriptionBillingService service,
                CancellationToken cancellationToken,
                ILogger<MySubscriptionsEndpoint> logger) =>
                await ExecuteAsync(context, service, cancellationToken, logger))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("Subscriptions");
    }

    private static async Task<IResult> ExecuteAsync(
        HttpContext? context,
        MaxioSubscriptionBillingService service,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        var userId = context?.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await service.GetMySubscriptionsAsync(userId, cancellationToken);
            return Results.Ok(subscriptions);
        }
        catch (AuthenticatedUserNotFoundException)
        {
            return Results.Unauthorized();
        }
        catch (MaxioConfigurationException exception)
        {
            logger?.LogError(exception, "Maxio billing is not configured.");
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is not configured.");
        }
        catch (Exception exception) when (SubscriptionPlansEndpoint.IsProviderFailure(exception))
        {
            logger?.LogError(exception, "Could not load subscriptions from Maxio.");
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Could not load subscriptions.");
        }
    }
}
