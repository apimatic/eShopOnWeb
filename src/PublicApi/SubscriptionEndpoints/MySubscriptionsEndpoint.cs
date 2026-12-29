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

/// <summary>
/// Lists the signed-in shopper's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) => await HandleAsync(user, service, ct))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointSupport.Execute(async () =>
        {
            var reference = SubscriptionEndpointSupport.CallerReference(user);
            if (reference is null)
            {
                return SubscriptionEndpointSupport.Unauthorized();
            }
            var result = await service.ListMySubscriptionsAsync(reference, ct);
            var response = new MySubscriptionsResponse(System.Guid.NewGuid()) { Truncated = result.Truncated };
            response.Subscriptions.AddRange(result.Subscriptions);
            return Results.Ok(response);
        });
}
