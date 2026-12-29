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

/// <summary>Cancels one of the caller's subscriptions immediately. Repeating the call is a success.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, UserSubscriptionRequest, ISubscriptionService, SubscriberResolver>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, SubscriberResolver resolver, CancellationToken ct) =>
                await HandleAsync(new UserSubscriptionRequest { User = user, CancellationToken = ct, SubscriptionId = subscriptionId }, service, resolver))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(UserSubscriptionRequest request, ISubscriptionService service, SubscriberResolver resolver)
    {
        try
        {
            var who = await resolver.ResolveAsync(request.User);
            var sub = await service.CancelAsync(who, request.SubscriptionId);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionResults.Problem(ex);
        }
    }
}
