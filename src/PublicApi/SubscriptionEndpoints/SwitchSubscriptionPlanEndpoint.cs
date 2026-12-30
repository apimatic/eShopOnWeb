using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the authenticated shopper's subscriptions to another plan, immediately. Idempotent.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, HttpContext context, UserManager<ApplicationUser> userManager, ISubscriptionBillingService billing) =>
            {
                return await SubscriptionEndpointSupport.ExecuteAsync(context, userManager,
                    subscriber =>
                    {
                        request.SubscriptionId = subscriptionId;
                        request.Subscriber = subscriber;
                        return HandleAsync(request, billing);
                    });
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var subscription = await billing.SwitchPlanAsync(request.Subscriber!, request.SubscriptionId, request.PlanHandle ?? string.Empty);

        var response = new SwitchSubscriptionPlanResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.From(subscription),
        };
        return Results.Ok(response);
    }
}
