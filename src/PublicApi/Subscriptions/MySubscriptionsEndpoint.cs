using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Returns the Maxio subscriptions belonging to the authenticated eShopOnWeb user.
/// </summary>
public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context,
             ISubscriptionIdentityResolver identity,
             ISubscriptionService service,
             CancellationToken ct) =>
            {
                var resolved = await identity.ResolveAsync(context.User, ct);
                return await HandleAsync(
                    new MySubscriptionsRequest { UserKey = resolved.UserKey, CancellationToken = ct }, service);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service)
    {
        var subscriptions = await service.GetMySubscriptionsAsync(request.UserKey, request.CancellationToken);
        var response = new MySubscriptionsResponse(request.CorrelationId())
        {
            Subscriptions = subscriptions.ToList()
        };
        return Results.Ok(response);
    }
}
