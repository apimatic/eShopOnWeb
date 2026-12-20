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

/// <summary>Lists the subscription plans in the configured Maxio product family.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionEndpointContext>
{
    private readonly ILogger<SubscriptionPlanListEndpoint> _logger;

    public SubscriptionPlanListEndpoint(ILogger<SubscriptionPlanListEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionEndpointContext context) => await HandleAsync(context))
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionEndpointContext context)
    {
        var response = new SubscriptionPlanListResponse(Guid.NewGuid());
        try
        {
            response.Plans = await context.Service.GetPlansAsync(context.RequestAborted);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointErrors.FromMaxio(exception, _logger);
        }
        catch (OptionsValidationException exception)
        {
            return SubscriptionEndpointErrors.FromOptions(exception, _logger);
        }

        return Results.Ok(response);
    }
}
