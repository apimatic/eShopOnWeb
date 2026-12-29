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
/// Cancels one of the caller's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionIdRequest, ISubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal principal, ISubscriptionService service, UserManager<ApplicationUser> userManager, CancellationToken ct) =>
            {
                var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, userManager);
                return await HandleAsync(new SubscriptionIdRequest { SubscriptionId = subscriptionId }, service, user, ct);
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
        try
        {
            var sub = await service.CancelAsync(user, request.SubscriptionId, ct);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
