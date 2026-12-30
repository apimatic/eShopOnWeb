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
/// Lists the caller's subscriptions (every state), as Maxio reports them.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, SubscriptionCommand, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriberResolver subscribers, ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var caller = await subscribers.ResolveAsync(user);
                if (caller is null)
                    return Results.Unauthorized();

                return await HandleAsync(new SubscriptionCommand(caller, cancellationToken), billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCommand request, ISubscriptionBillingService billing)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());
        var subscriptions = await billing.ListSubscriptionsAsync(request.Caller, request.CancellationToken);
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.From));
        return Results.Ok(response);
    }
}
