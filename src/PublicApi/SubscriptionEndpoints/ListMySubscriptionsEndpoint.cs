using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, MaxioSubscriptionService service, System.Threading.CancellationToken ct) =>
            {
                var user = SubscriptionSupport.UserKey(principal);
                if (user is null) return Results.Unauthorized();
                return await SubscriptionSupport.Run(() =>
                    HandleAsync(new SubscriptionRequest { User = user, RequestAborted = ct }, service));
            })
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionRequest request, MaxioSubscriptionService service)
    {
        var result = await service.ListMineAsync(request.User, request.RequestAborted);
        return Results.Ok(new ListSubscriptionsResponse(request.CorrelationId())
        {
            Subscriptions = result.Subscriptions.ToList(),
            Truncated = result.Truncated,
        });
    }
}
