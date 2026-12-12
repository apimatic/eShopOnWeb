using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan. The shopper is identified by the JWT only; a repeated or
/// concurrent request for the same plan never creates a second Maxio customer or subscription.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionCallContext>
{
    private readonly ILogger<SubscribeEndpoint> _logger;

    public SubscribeEndpoint(ILogger<SubscribeEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, [AsParameters] SubscriptionCallContext context) =>
            {
                return await HandleAsync(request, context);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status502BadGateway)
            .Produces(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionCallContext context)
    {
        var response = new SubscribeResponse(request.CorrelationId());
        if (context.UserName is not string userName)
        {
            return Results.Unauthorized();
        }

        using var scope = _logger.BeginScope("CorrelationId:{CorrelationId}", response.CorrelationId());

        var outcome = await context.Billing.SubscribeAsync(userName, request.PlanHandle?.Trim() ?? string.Empty, context.CancellationToken);
        response.Subscription = outcome.Subscription;
        response.AlreadySubscribed = !outcome.Created;

        return outcome.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
