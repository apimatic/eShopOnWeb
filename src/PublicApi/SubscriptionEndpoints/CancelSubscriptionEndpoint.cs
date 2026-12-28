using System.Threading;
using System.Threading.Tasks;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Cancels one of the authenticated user's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                SubscriptionHttp.Run(async () =>
                    Results.Ok(await service.CancelAsync(SubscriptionHttp.UserName(user), subscriptionId, ct))))
            .Produces<SubscriptionDto>()
            .Produces<ErrorBody>(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }
}
