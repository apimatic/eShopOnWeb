using System;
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
/// Lists the plans available in the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionService, HttpContext>
{
    private readonly ILogger<SubscriptionPlanListEndpoint> _logger;

    public SubscriptionPlanListEndpoint(ILogger<SubscriptionPlanListEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService service, HttpContext context) =>
            {
                return await HandleAsync(service, context);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, HttpContext context)
    {
        var correlationId = Guid.NewGuid();
        using var scope = SubscriptionEndpointSupport.LogScope(_logger, correlationId);
        using var budget = SubscriptionEndpointSupport.CreateBudget(context);

        try
        {
            var result = await service.ListPlansAsync(budget.Token);
            return Results.Ok(new ListSubscriptionPlansResponse(correlationId)
            {
                Plans = new System.Collections.Generic.List<SubscriptionPlanDto>(result.Plans),
                Truncated = result.Truncated
            });
        }
        catch (MaxioGatewayException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex);
        }
    }
}
