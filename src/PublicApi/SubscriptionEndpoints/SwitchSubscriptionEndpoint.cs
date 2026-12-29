using System.Security.Claims;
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

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, UserSubscriptionRequest, ISubscriptionService, SubscriberResolver>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleBody body, ClaimsPrincipal user, ISubscriptionService service, SubscriberResolver resolver, CancellationToken ct) =>
                await HandleAsync(new UserSubscriptionRequest { User = user, CancellationToken = ct, SubscriptionId = subscriptionId, PlanHandle = body?.PlanHandle }, service, resolver))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(UserSubscriptionRequest request, ISubscriptionService service, SubscriberResolver resolver)
    {
        try
        {
            var who = await resolver.ResolveAsync(request.User);
            var sub = await service.SwitchAsync(who, request.SubscriptionId, request.PlanHandle ?? "");
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionResults.Problem(ex);
        }
    }
}
