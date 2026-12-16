using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio.Endpoints;

public class RestartSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointResults.ExecuteAsync(ct, async token =>
                {
                    var username = MaxioEndpointResults.RequireUsername(user);
                    var subscription = await billing.RestartAsync(username, subscriptionId, token);
                    return Results.Ok(subscription);
                }))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}
