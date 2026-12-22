using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the available subscription plans from the configured Maxio product family.
/// </summary>
public class GetSubscriptionPlansEndpoint : IEndpoint<IResult, GetSubscriptionPlansRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (IMaxioSubscriptionService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new GetSubscriptionPlansRequest(cancellationToken), service);
            })
            .Produces<GetSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetSubscriptionPlansRequest request, IMaxioSubscriptionService service)
    {
        var response = new GetSubscriptionPlansResponse(request.CorrelationId());

        try
        {
            var plans = await service.GetPlansAsync(request.CancellationToken);
            response.Plans.AddRange(plans);
        }
        catch (MaxioConfigurationException ex)
        {
            return Results.Problem(
                detail: ex.Message,
                title: "Maxio integration is not configured",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (MaxioApiException ex)
        {
            return MaxioProblemResults.FromMaxioException(ex);
        }

        return Results.Ok(response);
    }
}