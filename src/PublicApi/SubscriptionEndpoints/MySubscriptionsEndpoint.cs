using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the calling shopper's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, ClaimsPrincipal user, HttpContext http) =>
                await HandleAsync(service, user, http.RequestAborted))
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service, ClaimsPrincipal user) =>
        HandleAsync(service, user, CancellationToken.None);

    private Task<IResult> HandleAsync(ISubscriptionService service, ClaimsPrincipal user, CancellationToken ct) =>
        SubscriptionEndpointResults.Guard(async () =>
        {
            var response = new ListSubscriptionsResponse(System.Guid.NewGuid());
            response.Subscriptions.AddRange(await service.ListMySubscriptionsAsync(user, ct));
            return Results.Ok(response);
        });
}
