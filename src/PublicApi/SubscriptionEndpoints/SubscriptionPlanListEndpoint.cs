using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the recurring plans available to an authenticated shopper.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext context, ISubscriptionBillingService billingService) =>
                await HandleAsync(context, billingService))
            .Produces<SubscriptionPlanListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists subscription plans",
                Description = "Lists the active plans in the configured Maxio product family"
            });
    }

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionBillingService billingService)
    {
        if (await SubscriptionEndpointHelpers.ResolveOwnerAsync(context) is null)
        {
            return Results.Unauthorized();
        }

        var response = new SubscriptionPlanListResponse(Guid.NewGuid());
        try
        {
            var plans = await billingService.GetPlansAsync(context.RequestAborted);
            foreach (var plan in plans)
            {
                response.Plans.Add(SubscriptionEndpointHelpers.ToDto(plan));
            }

            return Results.Ok(response);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointHelpers.FromBillingException(exception);
        }
    }
}
