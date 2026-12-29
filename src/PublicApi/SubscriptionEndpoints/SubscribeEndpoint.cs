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
/// Subscribes the caller to a plan (idempotent per caller and plan)
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (PlanRequestBody body, ClaimsPrincipal user, CallerIdentityResolver resolver, ISubscriptionService service, CancellationToken ct) =>
            {
                var caller = await resolver.ResolveAsync(user);
                if (caller is null) return Results.Unauthorized();
                return await HandleAsync(new SubscriptionRequest { Caller = caller, Cancellation = ct, PlanHandle = body?.PlanHandle }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Execute(async () =>
        {
            var sub = await service.SubscribeAsync(request.Caller!, request.PlanHandle!, request.Cancellation);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}
