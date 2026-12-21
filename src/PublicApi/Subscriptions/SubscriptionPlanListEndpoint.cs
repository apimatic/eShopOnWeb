using System;
using System.Collections.Generic;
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
/// Lists the subscription plans in the configured Maxio product family.
/// </summary>
public sealed class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly ILogger<SubscriptionPlanListEndpoint> _logger;

    public SubscriptionPlanListEndpoint(ILogger<SubscriptionPlanListEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(service, cancellationToken);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service) => HandleAsync(service, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid();
        try
        {
            var plans = await service.ListPlansAsync(cancellationToken);
            return Results.Ok(new ListSubscriptionPlansResponse(correlationId)
            {
                SubscriptionPlans = new List<SubscriptionPlanDto>(plans)
            });
        }
        catch (Exception exception)
        {
            return SubscriptionEndpointHelpers.MapException(exception, _logger, correlationId);
        }
    }
}
