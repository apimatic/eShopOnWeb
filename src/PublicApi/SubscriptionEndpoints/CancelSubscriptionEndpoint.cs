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

public class CancelSubscriptionRequest : BaseRequest
{
    public ClaimsPrincipal User { get; init; } = null!;
    public int SubscriptionId { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Cancels one of the caller's subscriptions (idempotent)
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelSubscriptionRequest { User = user, SubscriptionId = subscriptionId, Cancellation = ct }, service, users);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionService service,
        UserManager<ApplicationUser> users)
    {
        var shopper = await ShopperResolver.ResolveAsync(request.User, users);
        var response = new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await service.CancelAsync(shopper, request.SubscriptionId, request.Cancellation)
        };
        return Results.Ok(response);
    }
}
