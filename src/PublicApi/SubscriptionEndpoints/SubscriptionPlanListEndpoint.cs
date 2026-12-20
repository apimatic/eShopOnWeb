using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscription plans available in the configured Maxio product family.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new SubscriptionPlanListRequest { CancellationToken = cancellationToken }, subscriptionService);
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute(
                "Lists available subscription plans",
                "Reads active plans from the configured Maxio product family"));
    }

    public async Task<IResult> HandleAsync(SubscriptionPlanListRequest request, ISubscriptionService subscriptionService)
    {
        var plans = await subscriptionService.GetPlansAsync(request.CancellationToken);
        var response = new SubscriptionPlanListResponse(request.CorrelationId());
        response.Plans.AddRange(plans);
        return Results.Ok(response);
    }
}
