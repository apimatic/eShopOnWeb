using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscription plans available for purchase
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionService>
{
    private readonly ILogger<ListSubscriptionPlansEndpoint> _logger;

    public ListSubscriptionPlansEndpoint(ILogger<ListSubscriptionPlansEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionService subscriptionService) =>
            {
                try
                {
                    return await HandleAsync(subscriptionService);
                }
                catch (Exception ex)
                {
                    var errorResult = SubscriptionErrorMapper.Map(ex, _logger);
                    if (errorResult is not null)
                    {
                        return errorResult;
                    }

                    throw;
                }
            })
           .Produces<ListSubscriptionPlansResponse>()
           .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionService subscriptionService)
    {
        var response = new ListSubscriptionPlansResponse();

        var plans = await subscriptionService.GetPlansAsync();

        response.SubscriptionPlans.AddRange(plans.Select(plan => plan.ToDto()));

        return Results.Ok(response);
    }
}