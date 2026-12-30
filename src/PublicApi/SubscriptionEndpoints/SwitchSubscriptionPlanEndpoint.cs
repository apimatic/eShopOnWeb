using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the calling user's subscriptions to another plan, effective immediately.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, HttpContext, UserManager<ApplicationUser>>
{
    private readonly ISubscriptionBillingService _billing;

    public SwitchSubscriptionPlanEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanSelection body, HttpContext httpContext, UserManager<ApplicationUser> userManager) =>
            {
                return await HandleAsync(new SwitchSubscriptionPlanRequest(subscriptionId, body.PlanHandle), httpContext, userManager);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, HttpContext httpContext, UserManager<ApplicationUser> userManager)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.ValidationProblem(new System.Collections.Generic.Dictionary<string, string[]>
            {
                [nameof(request.PlanHandle)] = new[] { "planHandle is required." },
            });
        }

        var subscriber = await SubscriberResolver.ResolveAsync(httpContext.User, userManager);
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        var response = new SubscriptionChangeResponse(request.CorrelationId());
        var result = await _billing.SwitchPlanAsync(subscriber, request.SubscriptionId, request.PlanHandle.Trim(), httpContext.RequestAborted);

        response.Subscription = SubscriptionDto.From(result.Subscription);
        response.Changed = result.Changed;
        return Results.Ok(response);
    }
}
