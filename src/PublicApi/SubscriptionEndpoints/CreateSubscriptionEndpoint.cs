using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Idempotent per (shopper, plan): repeating the request
/// returns the subscription the first one created.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, BillingShopperResolver shoppers,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await shoppers.ResolveAsync(user);
                if (shopper is null)
                    return Results.Unauthorized();

                request.Shopper = shopper;
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscriptionResponse(request.CorrelationId());

        var subscription = await billing.SubscribeAsync(request.Shopper, request.PlanHandle, request.CancellationToken);

        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Created("api/my-subscriptions", response);
    }
}
