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

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribes the signed-in shopper to a plan, without card details
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal principal, MaxioBilling billing,
                UserManager<ApplicationUser> userManager, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Run(async () =>
                {
                    var userName = BillingEndpointHelpers.UserName(principal);
                    if (string.IsNullOrEmpty(userName))
                    {
                        return BillingEndpointHelpers.Refuse(401, "The token carries no user name.");
                    }
                    if (string.IsNullOrWhiteSpace(request?.PlanHandle))
                    {
                        return BillingEndpointHelpers.Refuse(400, "planHandle is required.");
                    }
                    var user = await userManager.FindByNameAsync(userName);
                    if (user == null || string.IsNullOrWhiteSpace(user.Email))
                    {
                        return BillingEndpointHelpers.Refuse(401, "The signed-in user is not known to the shop.");
                    }

                    var (view, created) = await billing.SubscribeAsync(userName, user.Email, request.PlanHandle.Trim(), ct);
                    return created
                        ? Results.Created($"api/subscriptions/{view.SubscriptionId}", view)
                        : Results.Ok(view);
                });
            })
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}
