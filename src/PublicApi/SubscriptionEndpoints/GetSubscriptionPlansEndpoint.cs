using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscription plans available in the configured Maxio product family
/// </summary>
public class GetSubscriptionPlansEndpoint : IEndpoint<IResult, IMaxioBillingService, HttpContext>
{
    private readonly IAppLogger<GetSubscriptionPlansEndpoint> _logger;

    public GetSubscriptionPlansEndpoint(IAppLogger<GetSubscriptionPlansEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            async (IMaxioBillingService billingService, HttpContext httpContext) =>
            {
                return await HandleAsync(billingService, httpContext);
            })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<GetSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(IMaxioBillingService billingService, HttpContext httpContext)
    {
        try
        {
            var plans = await billingService.GetPlansAsync(httpContext.RequestAborted);
            var response = new GetSubscriptionPlansResponse();
            foreach (var plan in plans)
            {
                response.Plans.Add(SubscriptionPlanDto.FromModel(plan));
            }

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning("Failed to load Maxio subscription plans: {Message}", ex.Message);
            return SubscriptionEndpointResults.FromMaxioException(ex);
        }
        catch (System.InvalidOperationException ex)
        {
            _logger.LogWarning("Maxio billing configuration is incomplete: {Message}", ex.Message);
            return SubscriptionEndpointResults.FromConfigurationError(ex);
        }
    }
}

public class GetSubscriptionPlansResponse : BaseResponse
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}
