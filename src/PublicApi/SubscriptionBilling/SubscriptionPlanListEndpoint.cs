using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>Lists the plans available to subscribe to in the configured Maxio family.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ClaimsPrincipal, CancellationToken>
{
    private readonly ISubscriptionService _subscriptionService;
    private readonly ILogger<SubscriptionPlanListEndpoint> _logger;

    public SubscriptionPlanListEndpoint(ISubscriptionService subscriptionService, ILogger<SubscriptionPlanListEndpoint> logger)
    {
        _subscriptionService = subscriptionService;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, CancellationToken cancellationToken) =>
                await HandleAsync(user, cancellationToken))
           .Produces<ListSubscriptionPlansResponse>()
           .WithTags("SubscriptionBilling");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.NewGuid();

        try
        {
            var plans = await _subscriptionService.GetPlansAsync(cancellationToken);
            var response = new ListSubscriptionPlansResponse(correlationId) { SubscriptionPlans = plans as List<SubscriptionPlanDto> ?? new List<SubscriptionPlanDto>(plans) };
            return Results.Ok(response);
        }
        catch (Exception exception)
        {
            return SubscriptionEndpointErrors.FromException(exception, _logger, correlationId);
        }
    }
}
