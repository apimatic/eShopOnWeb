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

public class ListMySubscriptionsRequest : BaseRequest
{
    public ClaimsPrincipal User { get; init; } = null!;
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Lists the caller's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users, CancellationToken ct) =>
            {
                return await HandleAsync(new ListMySubscriptionsRequest { User = user, Cancellation = ct }, service, users);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionService service,
        UserManager<ApplicationUser> users)
    {
        var shopper = await ShopperResolver.ResolveAsync(request.User, users);
        var response = new ListMySubscriptionsResponse(request.CorrelationId());
        response.Subscriptions.AddRange(await service.ListMineAsync(shopper, request.Cancellation));
        return Results.Ok(response);
    }
}
