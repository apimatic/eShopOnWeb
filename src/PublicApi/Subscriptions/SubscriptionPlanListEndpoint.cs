using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Lists the recurring plans available in the configured Maxio product family.
/// </summary>
public sealed class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionService>
{
    private static readonly AuthorizeAttribute JwtBearerAuthorization = new()
    {
        AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
    };

    private readonly ILogger<SubscriptionPlanListEndpoint> _logger;

    public SubscriptionPlanListEndpoint(ILogger<SubscriptionPlanListEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (
                SubscriptionService service,
                CancellationToken cancellationToken) => await HandleAsync(service, cancellationToken))
            .RequireAuthorization(JwtBearerAuthorization)
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionService service) => HandleAsync(service, CancellationToken.None);

    private async Task<IResult> HandleAsync(SubscriptionService service, CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await service.GetPlansAsync(cancellationToken));
        }
        catch (Exception exception) when (SubscriptionEndpointErrors.IsExpected(exception))
        {
            return SubscriptionEndpointErrors.ToProblem(exception, _logger);
        }
    }
}

internal static class SubscriptionEndpointErrors
{
    public static bool IsExpected(Exception exception) =>
        exception is MaxioApiException or HttpRequestException or TaskCanceledException or SubscriptionPlanNotFoundException or
            SubscriberNotFoundException or SubscriberProfileException or InvalidOperationException;

    public static IResult ToProblem(Exception exception, ILogger logger)
    {
        switch (exception)
        {
            case SubscriptionPlanNotFoundException:
                return Results.Problem(title: "The selected subscription plan is unavailable.", statusCode: StatusCodes.Status404NotFound);
            case SubscriberNotFoundException:
                return Results.Unauthorized();
            case SubscriberProfileException:
                return Results.Problem(title: "The account needs an email address before it can subscribe.", statusCode: StatusCodes.Status400BadRequest);
            case MaxioApiException maxioException:
                logger.LogError("Maxio Billing API request failed with HTTP {StatusCode}.", (int)maxioException.StatusCode);
                if (maxioException.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    var detail = maxioException.Errors.Count == 0 ? null : string.Join(" ", maxioException.Errors);
                    return Results.Problem(title: "Maxio could not enroll this subscription.", detail: detail, statusCode: StatusCodes.Status422UnprocessableEntity);
                }

                return Results.Problem(title: "The subscription provider could not complete the request.", statusCode: StatusCodes.Status502BadGateway);
            case HttpRequestException:
            case TaskCanceledException:
            case InvalidOperationException:
                logger.LogError(exception, "Maxio subscription request could not be completed.");
                return Results.Problem(title: "The subscription provider is temporarily unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
            default:
                logger.LogError(exception, "Subscription request could not be completed.");
                return Results.Problem(title: "The subscription request could not be completed.", statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
