using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the caller's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (System.Security.Claims.ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new MySubscriptionsRequest { User = user }, service, ct);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var shopper = await service.ResolveShopperAsync(request.User);
            var subs = await service.GetMySubscriptionsAsync(shopper, ct);
            return Results.Ok(new MySubscriptionsResponse(request.CorrelationId()) { Subscriptions = subs });
        });
}
