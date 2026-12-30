using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the calling shopper's subscriptions to another plan, effective immediately
/// (the new price is charged from the next billing period). Repeating the request is safe.
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint<IResult, SwitchSubscriptionPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user,
                IBillingCustomerResolver customers, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                request.SubscriptionId = subscriptionId;
                request.Caller = await customers.ResolveAsync(user);
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, billing);
            })
            .Produces<SwitchSubscriptionPlanResponse>()
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<ErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<ErrorDetails>(StatusCodes.Status409Conflict)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionPlanRequest request, ISubscriptionBillingService billing)
    {
        var response = new SwitchSubscriptionPlanResponse(request.CorrelationId());

        var subscription = await billing.SwitchPlanAsync(request.Caller!, request.SubscriptionId,
            request.PlanHandle ?? string.Empty, request.CancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}
