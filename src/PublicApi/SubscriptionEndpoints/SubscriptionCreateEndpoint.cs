using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Safe to repeat: the shopper's Maxio customer
/// and the subscription are addressed by deterministic references derived from the user id.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionEndpointContext>
{
    private readonly ILogger<SubscriptionCreateEndpoint> _logger;

    public SubscriptionCreateEndpoint(ILogger<SubscriptionCreateEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, SubscriptionEndpointContext context) =>
                await HandleAsync(request, context))
            .Produces<CreateSubscriptionResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionEndpointContext context)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "PlanHandle is required." });
        }

        var user = await SubscriptionUserResolver.ResolveAsync(context.Http, context.UserManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());
        try
        {
            var (subscription, created) = await context.Service.SubscribeAsync(user, request.PlanHandle,
                context.RequestAborted);
            response.Subscription = subscription;
            response.Created = created;

            return created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException exception)
        {
            return Results.NotFound(new { error = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Results.Problem(title: "Subscription could not be created", detail: exception.Message,
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointErrors.FromMaxio(exception, _logger);
        }
        catch (OptionsValidationException exception)
        {
            return SubscriptionEndpointErrors.FromOptions(exception, _logger);
        }
    }
}
