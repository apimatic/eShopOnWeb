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
/// Lists the signed-in shopper's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, ISubscriptionBillingService billing,
             UserManager<ApplicationUser> users, CancellationToken ct) => await HandleAsync(principal, billing, users, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal principal, ISubscriptionBillingService billing,
        UserManager<ApplicationUser> users, CancellationToken ct)
    {
        var caller = await SubscriptionCaller.ResolveAsync(principal, users);
        if (caller is null) return SubscriptionCaller.Unauthorized();
        try
        {
            var response = new ListMySubscriptionsResponse();
            response.Subscriptions.AddRange(await billing.ListSubscriptionsAsync(caller, ct));
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return SubscriptionCaller.Error(ex);
        }
    }
}
