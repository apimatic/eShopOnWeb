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
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SubscriptionIdRequest, ISubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest body, ClaimsPrincipal principal, ISubscriptionService service, UserManager<ApplicationUser> userManager, CancellationToken ct) =>
            {
                var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, userManager);
                return await HandleAsync(new SubscriptionIdRequest { SubscriptionId = subscriptionId, PlanHandle = body?.PlanHandle }, service, user, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionIdRequest request, ISubscriptionService service, UserManager<ApplicationUser> userManager) =>
        Task.FromResult(Results.Unauthorized());

    public async Task<IResult> HandleAsync(SubscriptionIdRequest request, ISubscriptionService service, BillingUser? user, CancellationToken ct)
    {
        if (user is null)
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Results.Problem("planHandle is required.", statusCode: StatusCodes.Status400BadRequest);
        try
        {
            var sub = await service.SwitchAsync(user, request.SubscriptionId, request.PlanHandle.Trim(), ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
