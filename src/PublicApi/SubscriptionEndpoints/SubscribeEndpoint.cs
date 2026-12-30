using System.Threading;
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
/// Subscribes the calling shopper to a plan. Idempotent: a repeated request (double-click, retry) returns the
/// subscription the first one created — 201 when this call created it, 200 when it already existed.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequestBody? body, HttpContext httpContext, UserManager<ApplicationUser> userManager,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var shopper = await ShopperIdentityResolver.ResolveAsync(httpContext.User, userManager);
                if (shopper is null) return Results.Unauthorized();

                return await HandleAsync(new SubscribeRequest(shopper, body?.PlanHandle, cancellationToken), billing);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService billing)
    {
        var response = new SubscribeResponse(request.CorrelationId());

        var result = await billing.SubscribeAsync(request.Shopper, request.PlanHandle ?? string.Empty, request.CancellationToken);
        response.Subscription = SubscriptionDto.From(result.Subscription);
        response.Created = result.Created;

        return result.Created
            ? Results.Created($"api/subscriptions/{response.Subscription.Id}", response)
            : Results.Ok(response);
    }
}
