using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. An existing subscription for the
/// same shopper and plan is returned unchanged (HTTP 200) instead of being duplicated.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
                await HandleAsync(request, user, subscriptionService, cancellationToken))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    // Interface member used by endpoint discovery; the route delegate supplies the caller below.
    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
        => HandleAsync(request, new ClaimsPrincipal(new ClaimsIdentity()), subscriptionService, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ClaimsPrincipal user,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "A planHandle is required." });
        }

        try
        {
            var customer = CustomerIdentity.FromPrincipal(user);
            var result = await subscriptionService.SubscribeAsync(customer, request.PlanHandle, cancellationToken);
            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = result.Subscription,
                Created = result.Created
            };

            return result.Created
                ? Results.Created($"/api/my-subscriptions/{result.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio rejected a subscription request for plan {PlanHandle}.", request.PlanHandle);
            return Results.Json(new
            {
                error = "The billing provider could not complete the subscription.",
                details = ex.Errors
            }, statusCode: StatusCodes.Status502BadGateway);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Subscription could not be created for plan {PlanHandle}.", request.PlanHandle);
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
