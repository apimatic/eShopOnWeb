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

public class SwitchSubscriptionRequest : BaseRequest
{
    public ClaimsPrincipal User { get; init; } = null!;
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleBody body, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                return await HandleAsync(new SwitchSubscriptionRequest
                {
                    User = user, SubscriptionId = subscriptionId, PlanHandle = body.Resolve(), Cancellation = ct
                }, service, users);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service,
        UserManager<ApplicationUser> users)
    {
        var shopper = await ShopperResolver.ResolveAsync(request.User, users);
        var response = new SubscriptionResponse(request.CorrelationId())
        {
            Subscription = await service.SwitchAsync(shopper, request.SubscriptionId, request.PlanHandle ?? "", request.Cancellation)
        };
        return Results.Ok(response);
    }
}
