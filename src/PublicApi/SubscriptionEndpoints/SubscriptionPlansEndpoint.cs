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

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionEndpointCall, MaxioSubscriptionService>
{
    private readonly ILogger<SubscriptionPlansEndpoint> _logger;

    public SubscriptionPlansEndpoint(ILogger<SubscriptionPlansEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            async (HttpContext context, MaxioSubscriptionService service) =>
                await HandleAsync(new SubscriptionEndpointCall(context.User, context.TraceIdentifier, context.RequestAborted), service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionEndpointCall request, MaxioSubscriptionService service)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["RequestId"] = request.RequestId
        });

        try
        {
            return Results.Ok(await service.GetPlansAsync(request.CancellationToken));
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
            _logger.LogError(ex, "Subscription plan request failed for request {RequestId}", request.RequestId);
            return Results.Problem("Subscription billing is temporarily unavailable.", statusCode: 500);
        }
    }
}
