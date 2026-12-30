using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Switches a subscription (cancelled ones included) to another plan
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal principal, MaxioBilling billing, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Run(async () =>
                {
                    var userName = BillingEndpointHelpers.UserName(principal);
                    if (string.IsNullOrEmpty(userName)) return BillingEndpointHelpers.Refuse(401, "The token carries no user name.");
                    if (string.IsNullOrWhiteSpace(request?.PlanHandle)) return BillingEndpointHelpers.Refuse(400, "planHandle is required.");
                    return Results.Ok(await billing.SwitchAsync(userName, subscriptionId, request.PlanHandle.Trim(), ct));
                });
            })
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }
}
