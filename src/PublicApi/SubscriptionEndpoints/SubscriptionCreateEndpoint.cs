using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the token's user to one plan from the configured Maxio family.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscriptionCreateRequest, ISubscriptionBillingService>
{
    private readonly ILogger<SubscriptionCreateEndpoint> _logger;

    public SubscriptionCreateEndpoint(ILogger<SubscriptionCreateEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionCreateRequest request, HttpContext context, ISubscriptionBillingService billing) =>
            {
                // Identity comes from the bearer token, never from the JSON body.
                request.CallerName = context.User.Identity?.Name;
                request.HttpRequestAborted = context.RequestAborted;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionCreateResponse>(StatusCodes.Status201Created)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<ErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<ErrorDetails>(StatusCodes.Status409Conflict)
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscriptionCreateRequest request, ISubscriptionBillingService billing)
    {
        _logger.LogInformation(
            "Subscribing {Caller} to plan {PlanHandle} (correlation {CorrelationId}).",
            request.CallerName,
            request.PlanHandle,
            request.CorrelationId());

        try
        {
            var subscription = await billing.SubscribeAsync(
                request.CallerName ?? string.Empty, request.PlanHandle, request.HttpRequestAborted);
            var response = new SubscriptionCreateResponse(request.CorrelationId())
            {
                Subscription = new SubscriptionDto(
                    subscription.Id,
                    subscription.Reference,
                    subscription.PlanHandle,
                    subscription.PlanName,
                    subscription.PriceInCents,
                    subscription.State,
                    subscription.NextBillingAtUtc)
            };

            return Results.Created($"api/subscriptions/{subscription.Id}", response);
        }
        catch (MaxioBillingException ex)
        {
            _logger.LogWarning(
                "Subscribe failed for {Caller} (correlation {CorrelationId}, status {Status}): {Message}",
                request.CallerName,
                request.CorrelationId(),
                ex.StatusCode,
                ex.Message);
            return Results.Json(
                new ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message },
                statusCode: ex.StatusCode);
        }
    }
}
