using System;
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
/// Lists the plans available for subscription from the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListRequest, HttpContext>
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
            async (HttpContext context, CancellationToken _) =>
                await HandleAsync(new SubscriptionPlanListRequest(), context))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlanListRequest request, HttpContext context)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());

        try
        {
            response.Plans.AddRange(await _subscriptionService.ListPlansAsync(context.RequestAborted));
        }
        catch (Exception ex)
        {
            return SubscriptionErrorResult.Create(ex, _logger, request.CorrelationId());
        }

        return Results.Ok(response);
    }
}
