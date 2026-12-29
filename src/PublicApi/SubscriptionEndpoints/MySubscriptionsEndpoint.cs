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

/// <summary>
/// Lists the caller's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, CallerIdentityResolver resolver, ISubscriptionService service, CancellationToken ct) =>
            {
                var caller = await resolver.ResolveAsync(user);
                if (caller is null) return Results.Unauthorized();
                return await HandleAsync(new SubscriptionRequest { Caller = caller, Cancellation = ct }, service);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Execute(async () =>
        {
            var subs = await service.ListMineAsync(request.Caller!, request.Cancellation);
            return Results.Ok(new MySubscriptionsResponse(request.CorrelationId()) { Subscriptions = new(subs) });
        });
}
