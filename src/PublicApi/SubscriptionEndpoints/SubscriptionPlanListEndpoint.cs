using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists available subscription plans from the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(subscriptionService, cancellationToken);
            })
            .Produces<SubscriptionPlanListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, CancellationToken cancellationToken = default)
    {
        try
        {
            var plans = await subscriptionService.GetPlansAsync(cancellationToken);
            var response = new SubscriptionPlanListResponse(Guid.NewGuid());
            response.Plans.AddRange(plans.Select(SubscriptionDtoMapper.ToDto));
            return Results.Ok(response);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointHelpers.FromMaxioApiException(exception);
        }
        catch (MaxioConfigurationException exception)
        {
            return SubscriptionEndpointHelpers.FromConfigurationException(exception);
        }
    }
}
