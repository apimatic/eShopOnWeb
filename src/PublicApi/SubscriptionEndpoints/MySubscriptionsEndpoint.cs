using System.Linq;
using System.Security.Claims;
using System.Threading;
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
/// Lists the calling user's subscriptions, read from Maxio.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
                SubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(principal, userManager, subscriptionService, cancellationToken);
            })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
        SubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var user = await BillingUserResolver.ResolveAsync(principal, userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.GetMySubscriptionsAsync(user, cancellationToken);

        var response = new MySubscriptionsResponse();
        response.Subscriptions.AddRange(result.Subscriptions.Select(s => s.ToDto()));
        response.PendingSubscriptions.AddRange(result.PendingEnrollments.Select(p => new PendingSubscriptionDto
        {
            PlanHandle = p.PlanHandle,
            SubscriptionReference = p.SubscriptionReference,
            Status = p.Status,
            RequestedAt = p.RequestedAt,
        }));

        return Results.Ok(response);
    }
}
