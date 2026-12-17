using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists subscription plans available in the configured Maxio product family
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionBillingService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(service, cancellationToken);
            })
            .Produces<List<SubscriptionPlanDto>>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionBillingService service)
    {
        return HandleAsync(service, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        ISubscriptionBillingService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var plans = await service.GetPlansAsync(cancellationToken);
            return Results.Ok(plans.ToList());
        }
        catch (Maxio.MaxioApiException ex)
        {
            return SubscriptionEndpointResults.FromMaxioException(ex);
        }
        catch (MaxioCatalogNotFoundException ex)
        {
            return SubscriptionEndpointResults.NotFound(ex.Message);
        }
    }
}
