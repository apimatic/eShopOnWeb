using System;
using System.Collections.Generic;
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

public sealed class SubscribeEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                SubscribeRequest request,
                HttpContext context,
                MaxioSubscriptionBillingService service,
                CancellationToken cancellationToken,
                ILogger<SubscribeEndpoint> logger) =>
                await ExecuteAsync(request, context, service, cancellationToken, logger))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<MySubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<MySubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("Subscriptions");
    }

    private static async Task<IResult> ExecuteAsync(
        SubscribeRequest request,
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

        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.PlanHandle)] = new[] { "Choose an available plan handle." }
            });
        }

        try
        {
            var result = await service.SubscribeAsync(userId, request.PlanHandle, cancellationToken);
            return result.Created
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { message = "That subscription plan is not available." });
        }
        catch (AuthenticatedUserNotFoundException)
        {
            return Results.Unauthorized();
        }
        catch (ExistingSubscriptionMismatchException exception)
        {
            logger?.LogError(exception, "A Maxio subscription reference resolved to a different customer or plan.");
            return Results.Conflict(new { message = "The existing subscription could not be matched to this request." });
        }
        catch (MaxioConfigurationException exception)
        {
            logger?.LogError(exception, "Maxio billing is not configured.");
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is not configured.");
        }
        catch (Exception exception) when (SubscriptionPlansEndpoint.IsProviderFailure(exception))
        {
            logger?.LogError(exception, "Maxio could not complete the subscription request.");
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Could not complete the subscription request.");
        }
    }
}
