using System;
using System.Linq;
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
/// Cancels one of the signed-in shopper's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService subscriptions, CancellationToken ct) =>
            {
                var response = new SubscriptionResponse(Guid.NewGuid());
                var username = SubscriptionEndpointSupport.Username(user);
                if (username is null) return SubscriptionEndpointSupport.Unauthorized();
                try
                {
                    var view = await subscriptions.Cancel(username, subscriptionId, ct);
                    response.Subscription = SubscriptionDto.From(view);
                    return Results.Ok(response);
                }
                catch (MaxioException ex)
                {
                    return SubscriptionEndpointSupport.Failure(ex, response.CorrelationId());
                }
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
