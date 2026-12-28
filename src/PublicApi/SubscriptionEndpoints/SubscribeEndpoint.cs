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
    public ClaimsPrincipal User { get; init; } = null!;
    public string? PlanHandle { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Subscribes the caller to a plan (idempotent: repeating it returns the same live subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleBody body, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                return await HandleAsync(new SubscribeRequest { User = user, PlanHandle = body.Resolve(), Cancellation = ct }, service, users);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service,
        UserManager<ApplicationUser> users)
    {
        var shopper = await ShopperResolver.ResolveAsync(request.User, users);
        var response = new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await service.SubscribeAsync(shopper, request.PlanHandle ?? "", request.Cancellation)
        };
        return Results.Ok(response);
    }
}
