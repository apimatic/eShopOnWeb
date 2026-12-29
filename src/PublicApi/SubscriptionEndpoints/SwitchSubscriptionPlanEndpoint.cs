using System.Net;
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
/// Moves one of the signed-in shopper's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal principal, ISubscriptionBillingService billing,
             UserManager<ApplicationUser> users, CancellationToken ct) => await HandleAsync(subscriptionId, request, principal, billing, users, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal principal,
        ISubscriptionBillingService billing, UserManager<ApplicationUser> users, CancellationToken ct)
    {
        var caller = await SubscriptionCaller.ResolveAsync(principal, users);
        if (caller is null) return SubscriptionCaller.Unauthorized();
        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
            return SubscriptionCaller.Error(HttpStatusCode.BadRequest, "planHandle is required.");
        try
        {
            var view = await billing.SwitchPlanAsync(caller, subscriptionId, request.PlanHandle, ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = view });
        }
        catch (BillingException ex)
        {
            return SubscriptionCaller.Error(ex);
        }
    }
}
