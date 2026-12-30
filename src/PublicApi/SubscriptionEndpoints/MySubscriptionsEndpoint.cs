using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the caller's subscriptions (plan, price, state, next billing date).</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionUserRequest, SubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, CancellationToken ct, SubscriptionBillingService service) =>
                await HandleAsync(new SubscriptionUserRequest(user.Identity!.Name!, ct), service))
            .Produces<System.Collections.Generic.IReadOnlyList<SubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionUserRequest request, SubscriptionBillingService service) =>
        Results.Ok(await service.ListMineAsync(request.UserName, request.Ct));
}
