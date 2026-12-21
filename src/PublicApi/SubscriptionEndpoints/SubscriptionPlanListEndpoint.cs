using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the recurring plans available in the configured Maxio product family.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService) => await HandleAsync(subscriptionService))
            .Produces<SubscriptionPlanListResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "List subscription plans",
                Description = "Lists the plans available for subscription from the configured Maxio product family.",
                OperationId = "subscriptions.listPlans",
                Tags = new[] { "SubscriptionEndpoints" }
            });
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        var plans = await subscriptionService.ListPlansAsync();
        var response = new SubscriptionPlanListResponse(Guid.NewGuid());
        response.Plans.AddRange(plans.Select(SubscriptionMapper.ToDto));
        return Results.Ok(response);
    }
}
