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

public class SwitchSubscriptionRequest
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string PlanHandle { get; set; } = "";
}

/// <summary>
/// Move one of the calling user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, CallerResolver resolver, ISubscriptionService service) =>
                await HandleAsync(subscriptionId, request, user, resolver, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, CallerResolver resolver, ISubscriptionService service) =>
        SubscriptionResults.Run(async () =>
        {
            var caller = await resolver.ResolveAsync(user);
            var subscription = await service.SwitchAsync(caller, subscriptionId, request.PlanHandle?.Trim() ?? "");
            return Results.Ok(new SubscriptionResponse { Subscription = subscription });
        });
}
