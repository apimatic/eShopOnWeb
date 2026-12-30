using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancels one of the caller's subscriptions, effective immediately. Repeating the request once it is canceled returns
/// it unchanged.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, SubscriptionCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriberResolver subscribers,
                ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await subscribers.ResolveAsync(user);
                if (caller is null)
                    return Results.Unauthorized();

                return await HandleAsync(new SubscriptionCommand(caller, cancellationToken, subscriptionId), billing);
            })
            .Produces<SubscriptionWriteResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCommand request, ISubscriptionBillingService billing)
    {
        var result = await billing.CancelAsync(request.Caller, request.SubscriptionId, request.CancellationToken);
        return Results.Ok(SubscriptionWriteResponse.From(request.CorrelationId(), result));
    }
}
