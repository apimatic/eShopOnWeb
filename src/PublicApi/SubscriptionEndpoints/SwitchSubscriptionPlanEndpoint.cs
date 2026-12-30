using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the authenticated shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user, BillingCustomerResolver customers,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(subscriptionId, request, user, customers, billing, cancellationToken);
            })
            .Produces<SubscriptionResponse>()
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionPlanRequest request, ClaimsPrincipal user,
        BillingCustomerResolver customers, ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var customer = await customers.ResolveAsync(user);
        if (customer is null)
            return Results.Unauthorized();

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            throw new SubscriptionBillingException(BillingFailureKind.InvalidRequest, "planHandle is required.");

        var subscription = await billing.SwitchPlanAsync(customer, subscriptionId, request.PlanHandle, cancellationToken);
        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Ok(response);
    }
}
