using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest
{
    /// <summary>Handle of the plan to subscribe to, e.g. one returned by GET api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = "";
}

public class SubscriptionResponse
{
    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>
/// Subscribe the calling user to a plan (idempotent: repeating returns the same subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, CallerResolver resolver, ISubscriptionService service) =>
                await HandleAsync(request, user, resolver, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, CallerResolver resolver, ISubscriptionService service) =>
        SubscriptionResults.Run(async () =>
        {
            var caller = await resolver.ResolveAsync(user);
            var subscription = await service.SubscribeAsync(caller, request.PlanHandle?.Trim() ?? "");
            return Results.Ok(new SubscriptionResponse { Subscription = subscription });
        });
}
