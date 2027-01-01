using System;
using System.Net.Http;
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

public sealed class SubscriptionPlansEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (
                MaxioSubscriptionBillingService service,
                CancellationToken cancellationToken,
                ILogger<SubscriptionPlansEndpoint> logger) =>
                await ExecuteAsync(service, cancellationToken, logger))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<SubscriptionPlanResponse[]>()
            .WithTags("Subscriptions");
    }

    private static async Task<IResult> ExecuteAsync(
        MaxioSubscriptionBillingService service,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        try
        {
            var plans = await service.GetPlansAsync(cancellationToken);
            return Results.Ok(plans);
        }
        catch (MaxioConfigurationException exception)
        {
            logger?.LogError(exception, "Maxio billing is not configured.");
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is not configured.");
        }
        catch (Exception exception) when (IsProviderFailure(exception))
        {
            logger?.LogError(exception, "Could not load subscription plans from Maxio.");
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Could not load subscription plans.");
        }
    }

    internal static bool IsProviderFailure(Exception exception) =>
        exception is MaxioApiException or HttpRequestException or TaskCanceledException or JsonException;
}
