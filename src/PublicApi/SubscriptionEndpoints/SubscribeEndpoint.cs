using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeEndpointCall, MaxioSubscriptionService>
{
    private readonly ILogger<SubscribeEndpoint> _logger;

    public SubscribeEndpoint(ILogger<SubscribeEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (SubscribeToPlanRequest request, HttpContext context, MaxioSubscriptionService service) =>
                await HandleAsync(new SubscribeEndpointCall(request, context.User, context.TraceIdentifier, context.RequestAborted), service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionSummaryDto>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeEndpointCall request, MaxioSubscriptionService service)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["RequestId"] = request.RequestId
        });

        try
        {
            var result = await service.SubscribeAsync(request.User, request.Request, request.CancellationToken);
            if (result.IsProvisioning)
            {
                return Results.Accepted(value: new { status = "provisioning", message = "The subscription is being confirmed by Maxio." });
            }

            if (result.Created)
            {
                return Results.Created("api/my-subscriptions", result.Subscription);
            }

            return Results.Ok(result.Subscription);
        }
        catch (MaxioBillingException ex)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Subscription request failed for request {RequestId}", request.RequestId);
            return Results.Problem("Subscription billing is temporarily unavailable.", statusCode: 500);
        }
    }
}
