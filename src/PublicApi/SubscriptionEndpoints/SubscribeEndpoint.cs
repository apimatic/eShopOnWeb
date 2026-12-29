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
/// Subscribes the caller to a plan (idempotent per user and plan)
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, PlanHandleRequest, ISubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, ClaimsPrincipal principal, ISubscriptionService service, UserManager<ApplicationUser> userManager, CancellationToken ct) =>
            {
                var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, userManager);
                return await HandleAsync(request, service, userManager, user, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(PlanHandleRequest request, ISubscriptionService service, UserManager<ApplicationUser> userManager) =>
        Task.FromResult(Results.Unauthorized());

    public async Task<IResult> HandleAsync(PlanHandleRequest request, ISubscriptionService service,
        UserManager<ApplicationUser> userManager, BillingUser? user, CancellationToken ct)
    {
        if (user is null)
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
            return Results.Problem("planHandle is required.", statusCode: StatusCodes.Status400BadRequest);

        try
        {
            var sub = await service.SubscribeAsync(user, request.PlanHandle.Trim(), ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
