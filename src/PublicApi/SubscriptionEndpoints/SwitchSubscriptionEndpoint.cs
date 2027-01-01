using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> users,
             ISubscriptionService subscriptions, CancellationToken ct) =>
            {
                var caller = await SubscriptionSupport.ResolveCallerAsync(user, users);
                if (caller == null) return Results.Unauthorized();
                var response = new SubscriptionResponse(request.CorrelationId());
                try
                {
                    response.Subscription = await subscriptions.SwitchPlanAsync(caller, subscriptionId, request.PlanHandle ?? "", ct);
                    return Results.Ok(response);
                }
                catch (BillingException ex)
                {
                    return SubscriptionSupport.ToResult(ex);
                }
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
