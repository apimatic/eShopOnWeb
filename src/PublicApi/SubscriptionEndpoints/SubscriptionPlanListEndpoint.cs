using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscription plans available from the configured Maxio catalog.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService subscriptionService) =>
            {
                if (!SubscriptionUser.TryGetKey(user, out var userKey))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new SubscriptionPlanListRequest(userKey), subscriptionService);
            })
            .Produces<SubscriptionPlanListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists subscription plans",
                Description = "Returns the active plans in the configured Maxio product family.",
                OperationId = "subscription.listPlans"
            });
    }

    public async Task<IResult> HandleAsync(SubscriptionPlanListRequest request, ISubscriptionService subscriptionService)
    {
        var response = new SubscriptionPlanListResponse(request.CorrelationId());
        var plans = await subscriptionService.GetPlansAsync(default);
        response.Plans.AddRange(plans);
        return Results.Ok(response);
    }
}
