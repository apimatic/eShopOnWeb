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

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan, without card details
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService service, CancellationToken ct) =>
            {
                var response = new SubscriptionDetailsResponse(System.Guid.NewGuid());
                response.Subscription = await service.SubscribeAsync(user, request.PlanHandle, ct);
                return Results.Created($"api/subscriptions/{response.Subscription.SubscriptionId}", response);
            })
            .Produces<SubscriptionDetailsResponse>(201)
            .WithTags("BillingEndpoints");
    }
}
