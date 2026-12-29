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
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the signed-in shopper's subscriptions immediately
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal principal, ISubscriptionBillingService billing,
             UserManager<ApplicationUser> users, CancellationToken ct) => await HandleAsync(subscriptionId, principal, billing, users, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal principal,
        ISubscriptionBillingService billing, UserManager<ApplicationUser> users, CancellationToken ct)
    {
        var caller = await SubscriptionCaller.ResolveAsync(principal, users);
        if (caller is null) return SubscriptionCaller.Unauthorized();
        try
        {
            var view = await billing.CancelAsync(caller, subscriptionId, ct);
            return Results.Ok(new SubscriptionResponse { Subscription = view });
        }
        catch (BillingException ex)
        {
            return SubscriptionCaller.Error(ex);
        }
    }
}
