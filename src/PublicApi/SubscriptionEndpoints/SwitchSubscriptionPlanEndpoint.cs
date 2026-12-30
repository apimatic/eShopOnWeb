using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the caller's subscriptions to another plan. Idempotent: a subscription already on the
/// requested plan is returned unchanged.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, int, SwitchSubscriptionPlanRequest, HttpContext>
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
            (int subscriptionId, SwitchSubscriptionPlanRequest request, HttpContext httpContext) =>
            {
                return await HandleAsync(subscriptionId, request, httpContext);
            })
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionPlanRequest request, HttpContext httpContext)
    {
        var response = new SubscriptionChangeResponse(request.CorrelationId());

        var customer = await httpContext.RequestServices.GetRequiredService<BillingCustomerResolver>().ResolveAsync(httpContext.User);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        var planHandle = request.ResolvedPlanHandle;
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailureKind.InvalidRequest, "planHandle is required.");
        }

        var change = await _billing.SwitchPlanAsync(customer, subscriptionId, planHandle, httpContext.RequestAborted);

        response.Subscription = SubscriptionDto.From(change.Subscription);
        response.Changed = change.Changed;
        return Results.Ok(response);
    }
}
